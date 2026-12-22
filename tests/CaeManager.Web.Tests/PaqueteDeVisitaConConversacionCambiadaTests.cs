using System.Text;
using CaeManager.Application.Common;
using CaeManager.Application.Visitas.Antelacion;
using CaeManager.Application.Visitas.Commands.CrearVisita;
using CaeManager.Application.Visitas.PaqueteDocumental;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using FluentAssertions.Execution;
using MediatR;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Doble = CaeManager.Web.Tests.LecturasTrasUnCambioDeOtroCircuitoTests.Doble;

namespace CaeManager.Web.Tests;

/// <summary>
/// Crear una Visita desde una Conversación deja en ella el paquete documental aunque la Conversación haya cambiado en la
/// base después de que el circuito la cargara: el contexto de datos vive lo que el circuito y EF no refresca lo que ya
/// rastrea. Usa el Command, el servicio y el repositorio reales sobre dos contextos con la misma base, con el interceptor
/// que renueva la versión; por eso vive aquí, donde está el <see cref="CaeManagerDbContext"/> real.
/// </summary>
public sealed class PaqueteDeVisitaConConversacionCambiadaTests : IAsyncLifetime
{
    private static readonly string[] Tablas =
    [
        "Empresas", "RelacionesEmpresariales", "Centros", "Trabajadores", "TiposDocumento", "Documentos", "Visitas",
        "VisitasTrabajadores", "Conversaciones", "Mensajes", "AdjuntosMensaje", "ParticipantesConversacion",
        "CambiosEstadoConversacion", "EventosConversacion", "SugerenciasVisitaCorreo"
    ];

    // Sin claves ajenas: solo se crean las tablas que usa el alta.
    private readonly SqliteConnection _conexion = new("Data Source=:memory:;Foreign Keys=False");
    private readonly Guid _tenant = Guid.NewGuid();
    private readonly Empresa _empresa = new("Contratista Demo SL", "B12345674");
    private readonly Centro _centro;
    private readonly Trabajador _trabajador;
    private readonly Conversacion _conversacion = new("Solicitud de visita");
    private readonly SugerenciaVisitaCorreo _sugerencia;
    private readonly AlmacenamientoEnMemoria _almacenamiento = new();
    private readonly RegistroDeAvisos _avisos = new();

    public PaqueteDeVisitaConConversacionCambiadaTests()
    {
        _centro = new Centro(Guid.NewGuid(), _empresa.Id, "Nave Norte");
        _trabajador = Trabajador.DeEmpresa(_empresa.Id, "Ana", "Prueba", "12345678Z");
        var solicitud = _conversacion.AgregarMensaje(
            DireccionMensaje.Entrante, _conversacion.Canal, "coordinacion@ejemplo.test", "<p>Solicitud</p>", DateTime.UtcNow.AddHours(-2));
        _sugerencia = new SugerenciaVisitaCorreo(solicitud.Id, _centro.Id, Hoy.AddDays(1), Hoy.AddDays(2), "Visita", 90, 90, 90);
    }

    private static DateOnly Hoy => DiaDeNegocio.Hoy();

    public async Task InitializeAsync()
    {
        await _conexion.OpenAsync();
        // La usan restricciones de Documentos y Conversaciones; es de PostgreSQL.
        _conexion.CreateFunction("num_nonnulls", (object?[] valores) => valores.Count(v => v is not null and not DBNull), isDeterministic: true);
        await using var contexto = CrearContexto();
        var guion = contexto.Database.GenerateCreateScript();
        foreach (var tabla in Tablas)
        {
            var inicio = guion.IndexOf($"CREATE TABLE \"{tabla}\"", StringComparison.Ordinal);
            inicio.Should().BeGreaterThanOrEqualTo(0, $"el guion generado debe incluir la tabla {tabla}");
            await using var orden = _conexion.CreateCommand();
            // El número de ticket lo pone un disparador de PostgreSQL; aquí se queda en su valor por defecto.
            orden.CommandText = guion[inicio..(guion.IndexOf("\n);", inicio, StringComparison.Ordinal) + 3)]
                .Replace("\"NumeroTicket\" > 0", "\"NumeroTicket\" >= 0", StringComparison.Ordinal);
            await orden.ExecuteNonQueryAsync();
        }

        var tipo = new TipoDocumento("Formación", null, aplicaVencimientoAutomatico: false, 1, AmbitoAplicacion.Trabajador);
        contexto.AddRange(
            _empresa, _centro, _trabajador, tipo, _conversacion, _sugerencia,
            Documento.DeTrabajador(_trabajador.Id, tipo.Id, Hoy.AddMonths(-1), VigenciaDocumento.VenceEl(Hoy.AddYears(1)), "formacion.pdf"));
        await contexto.SaveChangesAsync();
    }

    public async Task DisposeAsync() => await _conexion.DisposeAsync();

    [Fact]
    public async Task Sin_cambios_de_nadie_el_paquete_queda_en_la_Conversacion()
    {
        await using var circuito = CrearContexto();

        await CrearVisitaAsync(circuito);

        await ComprobarPaqueteAdjuntoAsync(entrantes: 1);
    }

    [Fact]
    public async Task Un_correo_que_entro_despues_de_cargar_la_Conversacion_no_deja_la_Visita_sin_paquete()
    {
        await using var circuito = CrearContexto();
        await new ConversacionRepository(circuito).ObtenerPorIdAsync(_conversacion.Id);
        await EntraOtroCorreoAsync();

        await CrearVisitaAsync(circuito);

        await ComprobarPaqueteAdjuntoAsync(entrantes: 2);
    }

    [Fact]
    public async Task Un_correo_que_entra_mientras_se_arma_el_paquete_no_deja_la_Visita_sin_paquete()
    {
        await using var circuito = CrearContexto();
        _almacenamiento.AlAbrir = EntraOtroCorreoAsync;

        await CrearVisitaAsync(circuito);

        await ComprobarPaqueteAdjuntoAsync(entrantes: 2);
    }

    [Fact]
    public async Task Un_choque_en_el_propio_guardado_se_sigue_detectando_y_queda_avisado()
    {
        // El cambio llega cuando el Mensaje con el paquete ya va a guardarse: la versión lo detecta, no se pisa lo que
        // guardó el otro y el fallo consta en el registro.
        await using var circuito = CrearContexto(new AntesDeGuardarElPaquete(EntraOtroCorreoAsync));

        await CrearVisitaAsync(circuito);

        _avisos.Mensajes.Should().ContainSingle().Which.Should().Contain(nameof(DbUpdateConcurrencyException));
        var guardada = await LeerConversacionAsync();
        guardada.Mensajes.Should().HaveCount(2).And.OnlyContain(m => m.Direccion == DireccionMensaje.Entrante);
    }

    private async Task CrearVisitaAsync(CaeManagerDbContext circuito)
    {
        var alcance = Doble.De<IAlcanceDatosService>();
        var paquete = new PaqueteDocumentalVisitaService(
            circuito, circuito, circuito, circuito, circuito, circuito, new ConversacionRepository(circuito),
            _almacenamiento, new RegistroDeAccesosNulo(), NullLogger<PaqueteDocumentalVisitaService>.Instance);
        var handler = new CrearVisitaCommandHandler(
            new VisitaRepository(circuito), new VisitaTrabajadorRepository(circuito), circuito, circuito, circuito,
            new SugerenciaVisitaCorreoRepository(circuito), circuito, paquete, Doble.De<IEvaluadorExpedienteVisitaService>(),
            Doble.De<ICurrentUserService>(), new PublicadorNulo(), circuito, _avisos, alcance);

        var resultado = await handler.Handle(
            new CrearVisitaCommand(_centro.Id, Hoy.AddDays(1), Hoy.AddDays(2), [_trabajador.Id], null, _sugerencia.Id), default);

        resultado.EsExitoso.Should().BeTrue();
        await using var comprobacion = CrearContexto();
        (await comprobacion.Visitas.CountAsync()).Should().Be(1, "la Visita se crea en todos los casos");
    }

    private async Task ComprobarPaqueteAdjuntoAsync(int entrantes)
    {
        var guardada = await LeerConversacionAsync();
        using var _ = new AssertionScope();
        _avisos.Mensajes.Should().BeEmpty();
        guardada.Mensajes.Count(m => m.Direccion == DireccionMensaje.Entrante).Should().Be(entrantes, "lo que guardó el otro se conserva");
        guardada.Mensajes.Where(m => m.Direccion == DireccionMensaje.Saliente).SelectMany(m => m.Adjuntos)
            .Should().ContainSingle("la Visita nace con su paquete documental").Which.TipoContenido.Should().Be("application/zip");
    }

    private async Task<Conversacion> LeerConversacionAsync()
    {
        await using var contexto = CrearContexto();
        return (await new ConversacionRepository(contexto).ObtenerPorIdAsync(_conversacion.Id))!;
    }

    private async Task EntraOtroCorreoAsync()
    {
        await using var ingesta = CrearContexto();
        var conversacion = (await new ConversacionRepository(ingesta).ObtenerPorIdAsync(_conversacion.Id))!;
        conversacion.AgregarMensaje(DireccionMensaje.Entrante, conversacion.Canal, "coordinacion@ejemplo.test", "<p>Otro</p>");
        await ingesta.SaveChangesAsync();
    }

    private CaeManagerDbContext CrearContexto(params IInterceptor[] ademas)
    {
        var tenant = new TenantActualAmbiental { TenantId = _tenant };
        return new CaeManagerDbContext(
            new DbContextOptionsBuilder<CaeManagerDbContext>().UseSqlite(_conexion)
                .AddInterceptors([new TenantSelladoInterceptor(tenant), new ConcurrenciaOptimistaInterceptor(), .. ademas]).Options,
            new EphemeralDataProtectionProvider(), tenant);
    }

    /// <summary>Ejecuta una vez la acción justo antes del guardado que lleva el Mensaje del paquete.</summary>
    private sealed class AntesDeGuardarElPaquete(Func<Task> accion) : SaveChangesInterceptor
    {
        private bool _hecho;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!_hecho && eventData.Context!.ChangeTracker.Entries<Mensaje>().Any(e => e.State == EntityState.Added))
            {
                _hecho = true;
                await accion();
            }
            return result;
        }
    }

    private sealed class AlmacenamientoEnMemoria : IFileStorageService
    {
        public Func<Task>? AlAbrir { get; set; }

        public Task<string> GuardarAsync(Stream contenido, string nombreArchivoOriginal, CancellationToken cancellationToken = default) =>
            Task.FromResult($"clave/{nombreArchivoOriginal}");

        public async Task<Stream> AbrirAsync(string identificador, CancellationToken cancellationToken = default)
        {
            if (AlAbrir is not null)
                await AlAbrir();
            return new MemoryStream(Encoding.UTF8.GetBytes("contenido"));
        }

        public Task EliminarAsync(string identificador, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class RegistroDeAccesosNulo : IRegistroAccesoDocumentoSensibleService
    {
        public Task RegistrarSiSensibleAsync(
            Guid documentoId, TipoAccesoDocumentoSensible tipoAcceso, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task RegistrarSiSensibleAsync(
            Guid recursoId, Guid tipoDocumentoId, TipoAccesoDocumentoSensible tipoAcceso, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class PublicadorNulo : IPublisher
    {
        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => Task.CompletedTask;
    }

    private sealed class RegistroDeAvisos : ILogger<CrearVisitaCommandHandler>
    {
        public List<string> Mensajes { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning)
                Mensajes.Add(formatter(state, exception));
        }
    }
}
