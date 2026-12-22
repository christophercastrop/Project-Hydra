using System.Data.Common;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Comunicaciones.Commands.ConfirmarIntencionConversacion;
using CaeManager.Application.Comunicaciones.Commands.GenerarRespuestaSugerida;
using CaeManager.Application.Comunicaciones.Commands.ResolverRespuestaSugerida;
using CaeManager.Application.Comunicaciones.Queries.ObtenerRespuestaSugerida;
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
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Doble = CaeManager.Web.Tests.LecturasTrasUnCambioDeOtroCircuitoTests.Doble;

namespace CaeManager.Web.Tests;

/// <summary>
/// La respuesta sugerida y la intención de un hilo se autorizan con las anclas que hay en la base. El circuito ya tiene la
/// conversación rastreada (abrió el hilo cuando era de su cartera), otra persona la reasigna desde otro contexto y el
/// circuito vuelve a pedir: con la instancia rastreada seguía dentro del alcance. Vive aquí porque necesita el rastreo del
/// <see cref="CaeManagerDbContext"/> real. La frontera entre Tenants bajo RLS la mide <c>RespuestaSugeridaBajoRlsTests</c>.
/// </summary>
public class RespuestaSugeridaTrasReasignarElHiloEnOtroCircuitoTests : IAsyncLifetime
{
    private static readonly string[] Tablas =
    [
        "Conversaciones", "Mensajes", "AdjuntosMensaje", "ParticipantesConversacion", "CambiosEstadoConversacion",
        "RespuestasSugeridas", "IntencionesConversacion"
    ];

    // Sin claves ajenas: solo se crean las tablas que leen estos handlers.
    private readonly SqliteConnection _conexion = new("Data Source=:memory:;Foreign Keys=False");
    private readonly Guid _tenant = Guid.NewGuid();
    private readonly Guid _clienteEmpresarialEnCartera = Guid.NewGuid();
    private readonly Guid _conversacionId;
    private readonly Conversacion _conversacion;
    private readonly RespuestaSugerida _sugerencia;
    private readonly IntencionConversacion _intencion;

    public RespuestaSugeridaTrasReasignarElHiloEnOtroCircuitoTests()
    {
        _conversacion = new Conversacion("Documentación", _clienteEmpresarialEnCartera);
        _conversacionId = _conversacion.Id;
        var mensajeId = Guid.NewGuid();
        _sugerencia = RespuestaSugerida.DeVega(_conversacionId, mensajeId, "<p>Borrador</p>", Guid.NewGuid(), DateTime.UtcNow);
        _intencion = new IntencionConversacion(_conversacionId, mensajeId, IntencionCae.Otras, ConfianzaIntencion.Baja);
    }

    public async Task InitializeAsync()
    {
        await _conexion.OpenAsync();
        // La usa una restricción de Conversaciones; es de PostgreSQL. El número de ticket lo pone allí un disparador.
        _conexion.CreateFunction("num_nonnulls", (object?[] valores) => valores.Count(v => v is not null and not DBNull), isDeterministic: true);
        await EjecutarAsync("PRAGMA ignore_check_constraints = ON");

        await using var contexto = CrearContexto(_tenant);
        var guion = contexto.Database.GenerateCreateScript();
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

    [Fact]
    public async Task La_consulta_deja_de_dar_la_sugerencia_del_hilo_reasignado_fuera_de_la_cartera()
    {
        await using var circuito = await CircuitoConElHiloAbiertoAsync();
        (await ObtenerAsync(circuito)).Should().NotBeNull("control: el hilo está en la cartera");

        await ReasignarDesdeOtroCircuitoAsync(Guid.NewGuid());

        (await ObtenerAsync(circuito)).Should().BeNull();
    }

    [Fact]
    public async Task La_consulta_da_la_sugerencia_del_hilo_que_entra_en_la_cartera()
    {
        await ReasignarDesdeOtroCircuitoAsync(Guid.NewGuid());
        await using var circuito = await CircuitoConElHiloAbiertoAsync();
        (await ObtenerAsync(circuito)).Should().BeNull("control: el hilo está fuera de la cartera");

        await ReasignarDesdeOtroCircuitoAsync(_clienteEmpresarialEnCartera);

        (await ObtenerAsync(circuito)).Should().NotBeNull();
    }

    /// <summary>Lo decide el filtro de Tenant en SQL, también con el hilo rastreado: es un control, no depende del rastreo.</summary>
    [Fact]
    public async Task La_consulta_no_da_la_sugerencia_de_otro_Tenant_aunque_el_hilo_este_rastreado()
    {
        var tenant = new TenantActualAmbiental { TenantId = _tenant };
        await using var circuito = CrearContexto(tenant);
        await circuito.Conversaciones.SingleAsync(c => c.Id == _conversacionId);
        (await ObtenerAsync(circuito)).Should().NotBeNull("control: es del Tenant de la sesión");

        tenant.TenantId = Guid.NewGuid();

        (await ObtenerAsync(circuito)).Should().BeNull();
    }

    [Theory]
    [InlineData(AccionRespuestaSugerida.Insertar)]
    [InlineData(AccionRespuestaSugerida.Descartar)]
    public async Task No_se_resuelve_la_sugerencia_del_hilo_reasignado_fuera_de_la_cartera(AccionRespuestaSugerida accion)
    {
        await using var circuito = await CircuitoConElHiloAbiertoAsync();
        await ReasignarDesdeOtroCircuitoAsync(Guid.NewGuid());

        var resultado = await new ResolverRespuestaSugeridaCommandHandler(
                circuito, new RespuestaSugeridaRepository(circuito), Cartera, Doble.De<ICurrentUserService>(Guid.NewGuid()), circuito)
            .Handle(new(_sugerencia.Id, accion), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Sugerencia.NoEncontrada");
        await using var comprobacion = CrearContexto(_tenant);
        (await comprobacion.RespuestasSugeridas.SingleAsync()).Estado.Should().Be(EstadoRespuestaSugerida.Propuesta);
    }

    [Fact]
    public async Task No_se_genera_una_sugerencia_en_el_hilo_reasignado_fuera_de_la_cartera()
    {
        await using var circuito = await CircuitoConElHiloAbiertoAsync();
        await ReasignarDesdeOtroCircuitoAsync(Guid.NewGuid());

        // El alcance es lo primero que se decide: con el usuario sin identificar, pasar de ahí daría «Sugerencia.SinAutor».
        var resultado = await new GenerarRespuestaSugeridaCommandHandler(
                circuito, new RespuestaSugeridaRepository(circuito), null!, null!, null!, null!, Cartera,
                Doble.De<ICurrentUserService>(), null!, circuito, circuito)
            .Handle(new(_conversacionId), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Conversacion.NoEncontrada");
    }

    [Fact]
    public async Task No_se_confirma_la_intencion_del_hilo_reasignado_fuera_de_la_cartera()
    {
        await using var circuito = await CircuitoConElHiloAbiertoAsync();
        await ReasignarDesdeOtroCircuitoAsync(Guid.NewGuid());

        var resultado = await Crear<ConfirmarIntencionConversacionCommandHandler>(circuito)
            .Handle(new(_conversacionId, IntencionCae.UrgenciaAcceso), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Conversacion.NoEncontrada");
        await using var comprobacion = CrearContexto(_tenant);
        (await comprobacion.IntencionesConversacion.SingleAsync()).ConfirmadaPorPersona.Should().BeFalse();
    }

    [Fact]
    public async Task Con_el_hilo_en_la_cartera_se_confirma_la_intencion_y_se_guarda()
    {
        await using var circuito = await CircuitoConElHiloAbiertoAsync();

        var resultado = await Crear<ConfirmarIntencionConversacionCommandHandler>(circuito)
            .Handle(new(_conversacionId, IntencionCae.UrgenciaAcceso), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        await using var comprobacion = CrearContexto(_tenant);
        (await comprobacion.IntencionesConversacion.SingleAsync()).IntencionActual.Should().Be(IntencionCae.UrgenciaAcceso);
    }

    private IAlcanceDatosService Cartera =>
        Doble.De<IAlcanceDatosService>((IReadOnlyList<Guid>)new[] { _clienteEmpresarialEnCartera });

    private Task<RespuestaSugeridaDto?> ObtenerAsync(CaeManagerDbContext circuito) =>
        Crear<ObtenerRespuestaSugeridaQueryHandler>(circuito).Handle(new(_conversacionId), CancellationToken.None);

    private T Crear<T>(CaeManagerDbContext circuito) where T : class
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
        servicios.AddSingleton<LecturaConVisibilidad>();
        return ActivatorUtilities.CreateInstance<T>(servicios.BuildServiceProvider());
    }

    private async Task<CaeManagerDbContext> CircuitoConElHiloAbiertoAsync()
    {
        var circuito = CrearContexto(_tenant);
        await circuito.Conversaciones.SingleAsync(c => c.Id == _conversacionId);
        return circuito;
    }

    private async Task ReasignarDesdeOtroCircuitoAsync(Guid clienteEmpresarialId)
    {
        await using var otro = CrearContexto(_tenant);
        (await otro.Conversaciones.SingleAsync(c => c.Id == _conversacionId)).AsignarCliente(clienteEmpresarialId);
        await otro.SaveChangesAsync();
    }

    private async Task EjecutarAsync(string sql)
    {
        await using var orden = _conexion.CreateCommand();
        orden.CommandText = sql;
        await orden.ExecuteNonQueryAsync();
    }

    private CaeManagerDbContext CrearContexto(Guid tenantId) => CrearContexto(new TenantActualAmbiental { TenantId = tenantId });

    private CaeManagerDbContext CrearContexto(TenantActualAmbiental tenant) => new(
        new DbContextOptionsBuilder<CaeManagerDbContext>().UseSqlite(_conexion)
            .AddInterceptors(new TenantSelladoInterceptor(tenant), new SoloLecturaSinServidor()).Options,
        new EphemeralDataProtectionProvider(), tenant);

    /// <summary>La instantánea se declara de solo lectura con una orden que SQLite no tiene; la transacción sí se abre.</summary>
    private sealed class SoloLecturaSinServidor : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(command.CommandText == "SET TRANSACTION READ ONLY" ? InterceptionResult<int>.SuppressWithResult(0) : result);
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
