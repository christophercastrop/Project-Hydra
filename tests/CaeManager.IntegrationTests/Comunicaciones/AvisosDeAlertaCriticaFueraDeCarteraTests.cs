using System.Data.Common;
using CaeManager.Application.Comercial.LineaOutbound;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Comunicaciones.Deteccion;
using CaeManager.Application.Notificaciones.Queries.ObtenerNotificacionesPendientes;
using CaeManager.Application.Plataforma;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Operaciones;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Comunicaciones;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CaeManager.IntegrationTests.Comunicaciones;

/// <summary>
/// El aviso de una alerta crítica no llega a un Coordinador CAE sin Asignación de Cartera que alcance la conversación, y quien
/// la pierde deja de leer el que ya tenía. Con el <see cref="AlcanceDatosService"/> real contra PostgreSQL; con la RLS,
/// en <see cref="AvisosDeAlertaCriticaBajoRlsTests"/>.
/// </summary>
public class AvisosDeAlertaCriticaFueraDeCarteraTests : IAsyncLifetime
{
    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly TenantActualAmbiental _tenant = new() { TenantId = Guid.NewGuid() };
    private readonly Guid _direccion = Guid.NewGuid();
    private readonly Guid _conCartera = Guid.NewGuid();
    private readonly Guid _conEquipo = Guid.NewGuid();
    private readonly Guid _sinCartera = Guid.NewGuid();
    private readonly Guid _gestorDelEquipo = Guid.NewGuid();
    private Guid _clienteEmpresarial;

    public async Task InitializeAsync()
    {
        await using var db = CrearContexto();
        await db.Database.MigrateAsync();
        db.Users.AddRange(Cuenta(_direccion), Cuenta(_conCartera), Cuenta(_conEquipo), Cuenta(_sinCartera));
        var cliente = Empresa.CrearComoCliente("Cliente empresarial", "B10380186", false, null, null);
        db.Empresas.Add(cliente);
        await db.SaveChangesAsync();
        _clienteEmpresarial = cliente.Id;

        db.Users.Add(Cuenta(_gestorDelEquipo, coordinador: _conEquipo));
        var ahora = DateTime.UtcNow;
        var raiz = AsignacionOperacion.Raiz(_tenant.TenantId!.Value, ServicioCae.Outbound, ahora.AddDays(-2), ahora);
        db.AsignacionesOperacion.Add(raiz);
        foreach (var persona in new[] { _conCartera, _gestorDelEquipo })
            db.AsignacionesCartera.Add(AsignacionCartera.Interna(raiz, persona, AmbitoAsignacion.Universal, ahora.AddDays(-1), null, ahora));
        await db.SaveChangesAsync();
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Solo_se_avisa_a_la_Direccion_CAE_y_a_los_Coordinadores_CAE_que_ven_la_conversacion(bool guardadaAntes, bool conCliente)
    {
        await AvisarAsync(guardadaAntes, conCliente);

        await using var db = CrearContexto();
        (await db.NotificacionesUsuario.Select(n => n.UsuarioDestinatarioId).ToListAsync())
            .Should().BeEquivalentTo([_direccion, _conCartera, _conEquipo]);
    }

    [Fact]
    public async Task Quien_pierde_la_cartera_despues_del_aviso_deja_de_leerlo()
    {
        await AvisarAsync(guardadaAntes: true, conCliente: true);
        (await AvisosQueLeeAsync(_conCartera, Roles.CoordinadorCae)).Should().Be(1, "control: con cartera lo lee");

        await using (var db = CrearContexto())
        {
            var cartera = await db.AsignacionesCartera.SingleAsync(c => c.UsuarioId == _conCartera);
            cartera.Cerrar(MotivoCierreAsignacion.Revocada, DateTime.UtcNow);
            await db.SaveChangesAsync();
        }

        (await AvisosQueLeeAsync(_conCartera, Roles.CoordinadorCae)).Should().Be(0);
        (await AvisosQueLeeAsync(_conEquipo, Roles.CoordinadorCae)).Should().Be(1, "la cartera de su equipo sigue vigente");
        (await AvisosQueLeeAsync(_direccion, Roles.DireccionCae)).Should().Be(1);
        await using var comprobacion = CrearContexto();
        (await comprobacion.NotificacionesUsuario.CountAsync(n => n.UsuarioDestinatarioId == _conCartera && !n.Leida))
            .Should().Be(1, "el aviso se oculta, no se borra ni se marca como leído");
    }

    [Fact]
    public async Task Si_falla_el_alcance_de_un_Coordinador_CAE_los_demas_que_la_ven_se_conservan()
    {
        await using var db = CrearContexto(new FallaAlConsultarA(_conCartera));
        var conversacion = new Conversacion("Requerimiento", _clienteEmpresarial);
        db.Conversaciones.Add(conversacion);
        var registro = new RegistroDeAvisos();

        (await QueVen(db, registro).FiltrarAsync(conversacion.Id, [_conCartera, _conEquipo, _sinCartera], CancellationToken.None))
            .Should().Equal([_conEquipo]);

        registro.Avisos.Should().ContainSingle().Which.Should()
            .Contain(_conCartera.ToString()).And.Contain(nameof(InvalidOperationException)).And.NotContain(FallaAlConsultarA.Texto);
    }

    [Fact]
    public async Task Una_cancelacion_al_calcular_el_alcance_se_propaga()
    {
        using var cancelacion = new CancellationTokenSource();
        await using var db = CrearContexto(new FallaAlConsultarA(_conCartera, cancelacion));
        var conversacion = new Conversacion("Requerimiento", _clienteEmpresarial);
        db.Conversaciones.Add(conversacion);

        await FluentActions.Awaiting(() => QueVen(db).FiltrarAsync(conversacion.Id, [_conCartera, _conEquipo], cancelacion.Token))
            .Should().ThrowAsync<Exception>();
    }

    private CoordinadoresQueVenConversacion QueVen(CaeManagerDbContext db, ILogger<CoordinadoresQueVenConversacion>? registro = null) =>
        new(db, _tenant, new TenantSoloInboundService(db, TimeProvider.System), registro ?? NullLogger<CoordinadoresQueVenConversacion>.Instance);

    private async Task AvisarAsync(bool guardadaAntes, bool conCliente)
    {
        await using var db = CrearContexto();
        var conversacion = new Conversacion("Requerimiento", conCliente ? _clienteEmpresarial : null);
        var mensaje = conversacion.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo,
            "empresa@example.test", "Inspección de Trabajo", DateTime.UtcNow);
        var alerta = new AlertaCriticaConversacion(mensaje, mensaje.CuerpoHtml, "inspección de trabajo", _tenant.TenantId!.Value, DateTime.UtcNow);
        db.Conversaciones.Add(conversacion);
        db.AlertasCriticasConversacion.Add(alerta);
        if (guardadaAntes) await db.SaveChangesAsync();

        // Avisar no usa la detección ni la IA.
        await new AlertaCriticaService(new AlertaCriticaRepository(db, _tenant), new NotificacionUsuarioRepository(db),
                new Directorio(_direccion, [_conCartera, _conEquipo, _sinCartera]), QueVen(db),
                _tenant, null!, null!, null!, NullLogger<AlertaCriticaService>.Instance)
            .AvisarAsync(alerta, confirmada: false, CancellationToken.None);
        await db.SaveChangesAsync();
    }

    private async Task<int> AvisosQueLeeAsync(Guid persona, string rol)
    {
        await using var db = CrearContexto();
        var sesion = new CurrentUserServiceFalso(persona, rol, _tenant.TenantId, papel: PapelActivo.TenantDeOrigen);
        var alcance = new AlcanceDatosService(db, sesion, _tenant, new SesionPrivilegiadaAusente());
        var visibles = new AvisosVisibles(LecturaConVisibilidadPruebas.Sobre(db), db, alcance, sesion, db, _tenant);
        return (await new ObtenerNotificacionesPendientesQueryHandler(new NotificacionUsuarioRepository(db), sesion, visibles)
            .Handle(new ObtenerNotificacionesPendientesQuery(), CancellationToken.None)).Count;
    }

    private ApplicationUser Cuenta(Guid id, Guid? coordinador = null) => new()
    {
        Id = id,
        UserName = $"u-{id:N}@ejemplo.test",
        Email = $"u-{id:N}@ejemplo.test",
        CoordinadorUsuarioId = coordinador,
        TenantId = _tenant.TenantId!.Value
    };

    private CaeManagerDbContext CrearContexto(params IInterceptor[] otros) =>
        new(new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadena, p => p.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors([new TenantSelladoInterceptor(_tenant), new ConcurrenciaOptimistaInterceptor(), .. otros]).Options,
            new EphemeralDataProtectionProvider(), _tenant);

    /// <summary>Falla la primera consulta que lleva a esa persona como parámetro; con una cancelación, cancela antes de fallar.</summary>
    private sealed class FallaAlConsultarA(Guid persona, CancellationTokenSource? cancelacion = null) : DbCommandInterceptor
    {
        public const string Texto = "correo-personal@example.test";

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (!command.Parameters.Cast<DbParameter>().Any(p => p.Value is Guid id && id == persona)) return new(result);
            cancelacion?.Cancel();
            throw new InvalidOperationException(Texto);
        }
    }

    private sealed class RegistroDeAvisos : ILogger<CoordinadoresQueVenConversacion>
    {
        public List<string> Avisos { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning) Avisos.Add(formatter(state, exception) + exception);
        }
    }

    private sealed class Directorio(Guid direccion, IReadOnlyList<Guid> coordinadores) : IDirectorioUsuariosService
    {
        public Task<IReadOnlyList<Guid>> ObtenerCuentasActivasConRolAsync(Guid tenantId, string rol, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<Guid>>(rol == Roles.DireccionCae ? [direccion] : coordinadores);
        public Task<bool> EsVisibleEnTenantActualAsync(Guid usuarioId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyDictionary<Guid, string>> ObtenerNombresVisiblesAsync(IReadOnlyCollection<Guid> usuarioIds, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Guid?> ObtenerTenantDeUsuarioAsync(Guid usuarioId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> EsCuentaActivaConRolAsync(Guid usuarioId, Guid tenantId, string rol, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
