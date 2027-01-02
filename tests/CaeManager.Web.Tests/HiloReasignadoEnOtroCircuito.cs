using System.Data.Common;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Plataforma;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Doble = CaeManager.Web.Tests.LecturasTrasUnCambioDeOtroCircuitoTests.Doble;

namespace CaeManager.Web.Tests;

/// <summary>
/// Una conversación que el circuito ya tiene rastreada y que otra persona reasigna desde otro contexto, sobre el
/// <see cref="CaeManagerDbContext"/> real: sin su rastreo no se reproduce el defecto (issue #757).
/// </summary>
public abstract class HiloReasignadoEnOtroCircuito : IAsyncLifetime
{
    private static readonly string[] Tablas =
    [
        "Conversaciones", "Mensajes", "AdjuntosMensaje", "ParticipantesConversacion", "CambiosEstadoConversacion",
        "RespuestasSugeridas", "IntencionesConversacion", "PropuestasRecordatorioConversacion", "EventosConversacion", "ContactosWhatsApp",
        "AcreditacionesDocumentoPlataforma", "RegistrosAuditoria", "NotasInternasConversacion", "ConexionesIntegracion",
        "CredencialesIntegracion", "LineasWhatsApp", "MiembrosPoolLinea",
        "MacrosRespuesta", "Visitas", "Empresas", "Centros", "Trabajadores", "ClasificacionesRuidoMensaje",
        "ClasificacionesRuidoDetalleGestion", "SugerenciasVisitaCorreo", "SugerenciasGestionCorreo", "DetallesSugerenciaGestionCorreo",
        "Asignaciones", "Gestiones", "AlertasCriticasConversacion", "Incidencias", "NotificacionesUsuario",
        "RegistrosTiempoGestion", "ParametrosSistema", "EventosWebhook", "AsignacionesOperacion", "DelegacionesTenant",
        "EventosBandejaSalida", "ProcesamientosEventoBandejaSalida"
    ];

    // Sin claves ajenas: solo se crean las tablas que leen estos handlers.
    private readonly SqliteConnection _conexion = new("Data Source=:memory:;Foreign Keys=False");

    // Una para todos los circuitos: lo que uno cifra (la credencial de un buzón) lo lee otro.
    private readonly EphemeralDataProtectionProvider _proteccion = new();
    protected readonly Guid _tenant = Guid.NewGuid();
    protected readonly Guid _clienteEmpresarialEnCartera = Guid.NewGuid();
    protected readonly Guid _conversacionId;
    protected readonly Guid _mensajeEntranteId;
    private readonly Conversacion _conversacion;
    protected readonly RespuestaSugerida _sugerencia;
    private readonly IntencionConversacion _intencion;

    protected HiloReasignadoEnOtroCircuito()
    {
        _conversacion = new Conversacion("Documentación", _clienteEmpresarialEnCartera);
        _conversacionId = _conversacion.Id;
        _mensajeEntranteId = _conversacion.AgregarMensaje(
            DireccionMensaje.Entrante, CanalConversacion.Correo, "contacto@ejemplo.es", "Adjunto la documentación").Id;
        var mensajeId = Guid.NewGuid();
        _sugerencia = RespuestaSugerida.DeVega(_conversacionId, _mensajeEntranteId, "<p>Borrador</p>", Guid.NewGuid(), DateTime.UtcNow);
        _intencion = new IntencionConversacion(_conversacionId, mensajeId, IntencionCae.Otras, ConfianzaIntencion.Baja);
    }

    public async Task InitializeAsync()
    {
        await _conexion.OpenAsync();
        // La usa una restricción de Conversaciones; es de PostgreSQL. El número de ticket lo pone allí un disparador.
        _conexion.CreateFunction("num_nonnulls", (object?[] valores) => valores.Count(v => v is not null and not DBNull), isDeterministic: true);
        _conexion.CreateFunction("btrim", (string valor) => valor.Trim(), isDeterministic: true);
        _conexion.CreateFunction("jsonb_typeof", (string valor) =>
        {
            using var json = System.Text.Json.JsonDocument.Parse(valor);
            return json.RootElement.ValueKind.ToString().ToLowerInvariant();
        }, isDeterministic: true);
        await EjecutarAsync("PRAGMA ignore_check_constraints = ON");

        await using var contexto = CrearContexto(_tenant);
        // El contador de revocaciones de una DelegacionTenant también lo pone un disparador: EF no lo escribe.
        var guion = contexto.Database.GenerateCreateScript()
            .Replace("\"Revocaciones\" INTEGER NOT NULL", "\"Revocaciones\" INTEGER NOT NULL DEFAULT 0", StringComparison.Ordinal);
        foreach (var tabla in Tablas)
        {
            var inicio = guion.IndexOf($"CREATE TABLE \"{tabla}\"", StringComparison.Ordinal);
            inicio.Should().BeGreaterThanOrEqualTo(0, $"el guion generado debe incluir la tabla {tabla}");
            await EjecutarAsync(guion[inicio..(guion.IndexOf("\n);", inicio, StringComparison.Ordinal) + 3)]);
        }

        contexto.AddRange(_conversacion, _sugerencia, _intencion);
        await contexto.SaveChangesAsync();
    }

    public async Task DisposeAsync() => await _conexion.DisposeAsync();

    protected IAlcanceDatosService Cartera =>
        Doble.De<IAlcanceDatosService>((IReadOnlyList<Guid>)new[] { _clienteEmpresarialEnCartera });

    /// <param name="propios">Dependencias de la prueba que sustituyen a las registradas aquí en el constructor de <typeparamref name="T"/>.</param>
    protected T Crear<T>(CaeManagerDbContext circuito, params object[] propios) where T : class
    {
        var servicios = new ServiceCollection();
        servicios.AddSingleton<IComunicacionesQueryContext>(circuito);
        servicios.AddSingleton<IUnitOfWork>(circuito);
        servicios.AddSingleton<IConversacionRepository>(new ConversacionRepository(circuito));
        servicios.AddSingleton<IIntencionConversacionRepository>(new IntencionConversacionRepository(circuito));
        servicios.AddSingleton(Cartera);
        servicios.AddSingleton<IInvalidadorAlcance, SinMemoria>();
        servicios.AddSingleton(Doble.De<IPoliticaNotaInterna>());
        servicios.AddSingleton<ISesionPrivilegiadaActual, SinSesionPrivilegiada>();
        servicios.AddSingleton<ICoordenadaSesionPrivilegiada, SinSesionPrivilegiada>();
        servicios.AddSingleton(new MemoriasDeAutorizacion(
            new SinMemoria(), [], Doble.De<ICurrentUserService>(PapelActivo.SinPapel), Doble.De<ICriterioDeOutbound>(false)));
        servicios.AddSingleton<LecturaConVisibilidad>();
        return ActivatorUtilities.CreateInstance<T>(servicios.BuildServiceProvider(), propios);
    }

    protected async Task<CaeManagerDbContext> CircuitoConElHiloAbiertoAsync()
    {
        var circuito = CrearContexto(_tenant);
        await circuito.Conversaciones.SingleAsync(c => c.Id == _conversacionId);
        return circuito;
    }

    protected Task ReasignarDesdeOtroCircuitoAsync(Guid clienteEmpresarialId) =>
        ReasignarDesdeOtroCircuitoAsync(_conversacionId, clienteEmpresarialId);

    protected async Task ReasignarDesdeOtroCircuitoAsync(Guid conversacionId, Guid clienteEmpresarialId)
    {
        await using var otro = CrearContexto(_tenant);
        (await otro.Conversaciones.SingleAsync(c => c.Id == conversacionId)).AsignarCliente(clienteEmpresarialId);
        await otro.SaveChangesAsync();
    }

    private async Task EjecutarAsync(string sql)
    {
        await using var orden = _conexion.CreateCommand();
        orden.CommandText = sql;
        await orden.ExecuteNonQueryAsync();
    }

    protected CaeManagerDbContext CrearContexto(Guid tenantId) => CrearContexto(new TenantActualAmbiental { TenantId = tenantId });

    protected CaeManagerDbContext CrearContexto(TenantActualAmbiental tenant) => CrearContexto(tenant, [], []);

    /// <summary>Con interceptores propios de la prueba delante y detrás de los del guardado.</summary>
    protected CaeManagerDbContext CrearContexto(
        TenantActualAmbiental tenant, IInterceptor[] delante, IInterceptor[] detras,
        Func<ExecutionStrategyDependencies, IExecutionStrategy>? estrategia = null) => new(
        new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseSqlite(_conexion, sqlite =>
            {
                if (estrategia is not null)
                    sqlite.ExecutionStrategy(estrategia);
            })
            .AddInterceptors(
                [.. delante, new TenantSelladoInterceptor(tenant), new ConcurrenciaOptimistaInterceptor(), new SoloLecturaSinServidor(), .. detras])
            .Options,
        _proteccion, tenant);

    /// <summary>La instantánea se declara de solo lectura con una orden que SQLite no tiene; la transacción sí se abre.</summary>
    private sealed class SoloLecturaSinServidor : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(command.CommandText == "SET TRANSACTION READ ONLY" ? InterceptionResult<int>.SuppressWithResult(0) : result);
    }

    /// <summary>Algo que pasa con cada guardado del circuito ya en marcha: después de leer y antes de escribir.</summary>
    protected sealed class AlGuardar(Func<Task> aviso) : SaveChangesInterceptor
    {
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            await aviso();
            return result;
        }
    }

    private sealed class SinMemoria : IInvalidadorAlcance
    {
        public void Invalidar() { }
    }

    private sealed class SinSesionPrivilegiada : ISesionPrivilegiadaActual, ICoordenadaSesionPrivilegiada
    {
        public bool HaySeleccionada => false;

        public Task<SesionPrivilegiadaActiva?> ObtenerAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<SesionPrivilegiadaActiva?>(null);

        public Task<SesionPrivilegiadaActiva?> RevalidarAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<SesionPrivilegiadaActiva?>(null);
    }
}
