using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.DarConsentimientoLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.RestablecerLecturaTenantTce;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.RevocarConsentimientoLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.RevocarLecturaTenantTce;
using CaeManager.Application.Inbound.ConsentimientoLectura.Queries.ObtenerQuienLee;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.AutorizacionesLectura;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.ConsentimientoLectura;

/// <summary>
/// Consentimiento único de lectura documental y revocación por Tenant TCE (B-09b, PR 1). Solo los da, revoca y restablece
/// el Administrador del Tenant TEC (B9-2, «como ya exige el Command actual»): con la puerta real
/// <see cref="AutorizacionInbound"/>, el Gestor CAE, Consulta, el papel Inbound y una Sesión Privilegiada de Soporte
/// TALVEG (sin papel ni rol de negocio) se quedan en ParticipanteTec; con una puerta que deja pasar, un rol que no es
/// Administrador se queda en <see cref="AutorizacionLecturaAutoridad.SoloAdministrador"/>. Ninguno guarda nada.
/// </summary>
public class ConsentimientoLecturaHandlersTests
{
    private const string Administrador = "Administrador";

    private readonly Guid _tenantTce = Guid.NewGuid();
    private readonly Guid _otroTce = Guid.NewGuid();
    private readonly RepositorioFalso _repositorio = new();
    private readonly LectorFalso _lector = new();
    private readonly UnitOfWorkFalso _unitOfWork = new();

    public ConsentimientoLecturaHandlersTests() =>
        _lector.Contratos.Add(new ContratoVinculadoTecDto(Guid.NewGuid(), _tenantTce, "Cliente S.A.", Guid.NewGuid(), "Planta",
            "Activo", new DateOnly(2026, 1, 1), null));

    private static UsuarioConPapel Admin() => new(Guid.NewGuid(), Administrador, PapelActivo.TenantDeOrigen);

    // ── Autoridad ─────────────────────────────────────────────────────────────────────

    public static TheoryData<string?, PapelActivo> QuienesNoTienenParticipanteTec => new()
    {
        { "GestorCae", PapelActivo.TenantDeOrigen },
        { "Consulta", PapelActivo.TenantDeOrigen },
        { Administrador, PapelActivo.Inbound },
        // Sesión Privilegiada de Soporte TALVEG: el plano 3 no tiene papel ni rol de negocio.
        { null, PapelActivo.SinPapel },
    };

    [Theory]
    [MemberData(nameof(QuienesNoTienenParticipanteTec))]
    public async Task Sin_ParticipanteTec_nadie_da_revoca_ni_restablece_y_no_se_guarda_nada(string? rol, PapelActivo papel)
    {
        PrepararRevocacionVigente(_otroTce);
        var consentimiento = PrepararConsentimiento();
        var usuario = new UsuarioConPapel(Guid.NewGuid(), rol, papel);
        var puerta = new AutorizacionInbound(usuario);

        foreach (var resultado in await EjecutarTodosAsync(usuario, puerta))
            resultado.Error.Codigo.Should().Be(AutorizacionInboundErrores.SinCapacidad.Codigo);

        AssertSinCambios(consentimiento);
        (await Quien(usuario, puerta).Handle(new ObtenerQuienLeeQuery(), CancellationToken.None)).Should().BeNull();
    }

    [Theory]
    [InlineData("GestorCae")]
    [InlineData("CoordinadorCae")]
    [InlineData("DireccionCae")]
    [InlineData("Consulta")]
    [InlineData(null)]
    public async Task Con_la_capacidad_pero_sin_rol_Administrador_tampoco_y_no_se_guarda_nada(string? rol)
    {
        PrepararRevocacionVigente(_otroTce);
        var consentimiento = PrepararConsentimiento();
        var usuario = new UsuarioConPapel(Guid.NewGuid(), rol, PapelActivo.TenantDeOrigen);
        var puerta = new AutorizacionInboundQuePermite();

        foreach (var resultado in await EjecutarTodosAsync(usuario, puerta))
            resultado.Error.Codigo.Should().Be(AutorizacionLecturaAutoridad.SoloAdministrador.Codigo);

        AssertSinCambios(consentimiento);
        (await Quien(usuario, puerta).Handle(new ObtenerQuienLeeQuery(), CancellationToken.None)).Should().BeNull();
    }

    [Theory]
    [InlineData(PapelActivo.TenantDeOrigen)]
    [InlineData(PapelActivo.Outbound)]
    public async Task El_Administrador_del_Tenant_TEC_da_el_consentimiento_en_su_Tenant_o_como_Operador_CAE_que_lo_opera(PapelActivo papel)
    {
        var usuario = new UsuarioConPapel(Guid.NewGuid(), Administrador, papel);

        var resultado = await Dar(usuario).Handle(new DarConsentimientoLecturaCommand("v1"), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        var consentimiento = _repositorio.Consentimientos.Should().ContainSingle().Subject;
        consentimiento.VersionTexto.Should().Be("v1");
        consentimiento.EstaRevocado.Should().BeFalse();
        _unitOfWork.VecesGuardado.Should().Be(1);
    }

    // ── Consentimiento ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task No_hay_dos_consentimientos_sin_revocar_y_revocado_se_puede_volver_a_consentir()
    {
        var admin = Admin();
        (await Dar(admin).Handle(new DarConsentimientoLecturaCommand("v1"), CancellationToken.None)).EsExitoso.Should().BeTrue();

        var doble = await Dar(admin).Handle(new DarConsentimientoLecturaCommand("v2"), CancellationToken.None);
        doble.Error.Codigo.Should().Be(ConsentimientoLecturaErrores.YaDado.Codigo);
        _repositorio.Consentimientos.Should().ContainSingle();

        (await RevocarGlobal(admin).Handle(new RevocarConsentimientoLecturaCommand(), CancellationToken.None)).EsExitoso.Should().BeTrue();
        (await Dar(admin).Handle(new DarConsentimientoLecturaCommand("v2"), CancellationToken.None)).EsExitoso.Should().BeTrue();

        _repositorio.Consentimientos.Should().HaveCount(2);
        _repositorio.Consentimientos.Count(c => !c.EstaRevocado).Should().Be(1);
        _unitOfWork.VecesGuardado.Should().Be(3);
    }

    [Fact]
    public async Task Revocar_el_consentimiento_sin_tenerlo_o_por_segunda_vez_falla_sin_guardar()
    {
        var admin = Admin();
        (await RevocarGlobal(admin).Handle(new RevocarConsentimientoLecturaCommand(), CancellationToken.None))
            .Error.Codigo.Should().Be(ConsentimientoLecturaErrores.SinConsentimiento.Codigo);

        var consentimiento = PrepararConsentimiento();
        (await RevocarGlobal(admin).Handle(new RevocarConsentimientoLecturaCommand(), CancellationToken.None)).EsExitoso.Should().BeTrue();
        consentimiento.EstaRevocado.Should().BeTrue();

        (await RevocarGlobal(admin).Handle(new RevocarConsentimientoLecturaCommand(), CancellationToken.None))
            .Error.Codigo.Should().Be(ConsentimientoLecturaErrores.SinConsentimiento.Codigo);
        _unitOfWork.VecesGuardado.Should().Be(1);
    }

    // ── Revocación por Tenant TCE ─────────────────────────────────────────────────────

    [Fact]
    public async Task Revocar_un_Tenant_TCE_sin_contrato_vinculado_falla_sin_guardar_aunque_exista()
    {
        var sinContrato = Guid.NewGuid();

        var resultado = await RevocarTce(Admin()).Handle(new RevocarLecturaTenantTceCommand(sinContrato), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(ConsentimientoLecturaErrores.SinContratoVinculado.Codigo);
        _repositorio.Revocaciones.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Revocar_y_restablecer_un_Tenant_TCE_una_vez_cada_uno()
    {
        var admin = Admin();
        (await RevocarTce(admin).Handle(new RevocarLecturaTenantTceCommand(_tenantTce), CancellationToken.None)).EsExitoso.Should().BeTrue();
        var revocacion = _repositorio.Revocaciones.Should().ContainSingle().Subject;
        revocacion.TenantTceId.Should().Be(_tenantTce);
        revocacion.EstaVigente.Should().BeTrue();

        (await RevocarTce(admin).Handle(new RevocarLecturaTenantTceCommand(_tenantTce), CancellationToken.None))
            .Error.Codigo.Should().Be(ConsentimientoLecturaErrores.LecturaYaRevocada.Codigo);
        _repositorio.Revocaciones.Should().ContainSingle();

        (await Restablecer(admin).Handle(new RestablecerLecturaTenantTceCommand(_tenantTce), CancellationToken.None)).EsExitoso.Should().BeTrue();
        revocacion.EstaVigente.Should().BeFalse();

        (await Restablecer(admin).Handle(new RestablecerLecturaTenantTceCommand(_tenantTce), CancellationToken.None))
            .Error.Codigo.Should().Be(ConsentimientoLecturaErrores.SinRevocacion.Codigo);
        _unitOfWork.VecesGuardado.Should().Be(2);

        (await RevocarTce(admin).Handle(new RevocarLecturaTenantTceCommand(_tenantTce), CancellationToken.None)).EsExitoso.Should().BeTrue(
            "revocar de nuevo es otra fila");
        _repositorio.Revocaciones.Should().HaveCount(2);
    }

    [Fact]
    public async Task Restablecer_sin_revocacion_vigente_falla_sin_guardar()
    {
        (await Restablecer(Admin()).Handle(new RestablecerLecturaTenantTceCommand(_tenantTce), CancellationToken.None))
            .Error.Codigo.Should().Be(ConsentimientoLecturaErrores.SinRevocacion.Codigo);
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    /// <summary>Regla confirmada por Chris, 2026-12-02.</summary>
    [Fact]
    public async Task La_revocacion_de_un_Tenant_TCE_sobrevive_a_la_revocacion_global_y_a_un_consentimiento_nuevo()
    {
        var admin = Admin();
        (await Dar(admin).Handle(new DarConsentimientoLecturaCommand("v1"), CancellationToken.None)).EsExitoso.Should().BeTrue();
        (await RevocarTce(admin).Handle(new RevocarLecturaTenantTceCommand(_tenantTce), CancellationToken.None)).EsExitoso.Should().BeTrue();
        (await RevocarGlobal(admin).Handle(new RevocarConsentimientoLecturaCommand(), CancellationToken.None)).EsExitoso.Should().BeTrue();
        (await Dar(admin).Handle(new DarConsentimientoLecturaCommand("v2"), CancellationToken.None)).EsExitoso.Should().BeTrue();

        _repositorio.Revocaciones.Should().ContainSingle().Which.EstaVigente.Should().BeTrue();
    }

    // ── Panorama ──────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task El_panorama_da_el_consentimiento_sin_id_y_cada_Tenant_TCE_con_su_revocacion_confirmacion_y_contratos()
    {
        var otorgante = Guid.NewGuid();
        _repositorio.Consentimientos.Add(ConsentimientoLecturaDocumental.Otorgar(otorgante, "v1", new DateTime(2026, 11, 10, 8, 0, 0, DateTimeKind.Utc)));
        _repositorio.Confirmaciones.Add(ConfirmacionTenantTce.Confirmar(_tenantTce, otorgante, DateTime.UtcNow));
        _repositorio.Asignaciones.Add(AsignacionTrabajadorContratoAcceso.Asignar(
            _tenantTce, _lector.Contratos[0].ContratoAccesoId, _lector.Contratos[0].CentroId, Guid.NewGuid(), otorgante, DateTime.UtcNow));
        var soloRevocado = PrepararRevocacionVigente(_otroTce);
        var directorio = new DirectorioFalso(new Dictionary<Guid, string> { [otorgante] = "Javier Lacasa" });

        var panorama = await Quien(Admin(), new AutorizacionInboundQuePermite(), directorio)
            .Handle(new ObtenerQuienLeeQuery(), CancellationToken.None);

        panorama.Should().NotBeNull();
        panorama!.Consentimiento.Should().Be(new ConsentimientoVigenteDto(new DateTime(2026, 11, 10, 8, 0, 0, DateTimeKind.Utc), "v1", "Javier Lacasa"));
        var conContrato = panorama.TenantsTce.Single(t => t.TenantTceId == _tenantTce);
        conContrato.Nombre.Should().Be("Cliente S.A.");
        conContrato.RevocadaEnUtc.Should().BeNull();
        conContrato.Confirmacion.Should().Be(EstadoConfirmacionPar.Confirmado);
        conContrato.TrabajadoresAsignados.Should().Be(1);
        conContrato.Contratos.Should().ContainSingle().Which.CentroNombre.Should().Be("Planta");
        var revocado = panorama.TenantsTce.Single(t => t.TenantTceId == _otroTce);
        revocado.Nombre.Should().BeNull("sin contrato vinculado no hay razón social que decir, y no se inventa");
        revocado.RevocadaEnUtc.Should().Be(soloRevocado.RevocadaEnUtc);
        revocado.Confirmacion.Should().Be(EstadoConfirmacionPar.SinDecidir);
        revocado.Contratos.Should().BeEmpty();
    }

    // ── Andamiaje ─────────────────────────────────────────────────────────────────────

    private DarConsentimientoLecturaCommandHandler Dar(ICurrentUserService usuario, IAutorizacionInbound? puerta = null) =>
        new(_repositorio, usuario, TimeProvider.System, _unitOfWork, puerta ?? new AutorizacionInbound(usuario));

    private RevocarConsentimientoLecturaCommandHandler RevocarGlobal(ICurrentUserService usuario, IAutorizacionInbound? puerta = null) =>
        new(_repositorio, usuario, TimeProvider.System, _unitOfWork, puerta ?? new AutorizacionInbound(usuario));

    private RevocarLecturaTenantTceCommandHandler RevocarTce(ICurrentUserService usuario, IAutorizacionInbound? puerta = null) =>
        new(_repositorio, _lector, usuario, TimeProvider.System, _unitOfWork, puerta ?? new AutorizacionInbound(usuario));

    private RestablecerLecturaTenantTceCommandHandler Restablecer(ICurrentUserService usuario, IAutorizacionInbound? puerta = null) =>
        new(_repositorio, usuario, TimeProvider.System, _unitOfWork, puerta ?? new AutorizacionInbound(usuario));

    private ObtenerQuienLeeQueryHandler Quien(ICurrentUserService usuario, IAutorizacionInbound puerta, IDirectorioUsuariosService? directorio = null) =>
        new(new QueryContextFalso(_repositorio), _lector, directorio ?? new DirectorioFalso(new Dictionary<Guid, string>()), usuario, puerta);

    private async Task<List<Result>> EjecutarTodosAsync(ICurrentUserService usuario, IAutorizacionInbound puerta) =>
    [
        await Dar(usuario, puerta).Handle(new DarConsentimientoLecturaCommand("v2"), CancellationToken.None),
        await RevocarGlobal(usuario, puerta).Handle(new RevocarConsentimientoLecturaCommand(), CancellationToken.None),
        await RevocarTce(usuario, puerta).Handle(new RevocarLecturaTenantTceCommand(_tenantTce), CancellationToken.None),
        await Restablecer(usuario, puerta).Handle(new RestablecerLecturaTenantTceCommand(_otroTce), CancellationToken.None),
    ];

    private ConsentimientoLecturaDocumental PrepararConsentimiento()
    {
        var consentimiento = ConsentimientoLecturaDocumental.Otorgar(Guid.NewGuid(), "v1", DateTime.UtcNow.AddMinutes(-5));
        _repositorio.Consentimientos.Add(consentimiento);
        return consentimiento;
    }

    private RevocacionLecturaTenantTce PrepararRevocacionVigente(Guid tenantTce)
    {
        var revocacion = RevocacionLecturaTenantTce.Revocar(tenantTce, Guid.NewGuid(), DateTime.UtcNow.AddMinutes(-5));
        _repositorio.Revocaciones.Add(revocacion);
        return revocacion;
    }

    private void AssertSinCambios(ConsentimientoLecturaDocumental consentimiento)
    {
        _repositorio.Consentimientos.Should().ContainSingle().Which.Should().BeSameAs(consentimiento);
        consentimiento.EstaRevocado.Should().BeFalse();
        _repositorio.Revocaciones.Should().ContainSingle().Which.EstaVigente.Should().BeTrue();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    /// <summary>
    /// Como el real, solo ve el Tenant actual: las filas de otro Tenant no están en la lista (en la base las oculta RLS).
    /// </summary>
    private sealed class RepositorioFalso : IConsentimientoLecturaRepository
    {
        public List<ConsentimientoLecturaDocumental> Consentimientos { get; } = [];
        public List<RevocacionLecturaTenantTce> Revocaciones { get; } = [];
        public List<ConfirmacionTenantTce> Confirmaciones { get; } = [];
        public List<AsignacionTrabajadorContratoAcceso> Asignaciones { get; } = [];

        public Task<ConsentimientoLecturaDocumental?> ObtenerConsentimientoSinRevocarAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Consentimientos.FirstOrDefault(c => !c.EstaRevocado));

        public void AgregarConsentimiento(ConsentimientoLecturaDocumental consentimiento) => Consentimientos.Add(consentimiento);

        public Task<RevocacionLecturaTenantTce?> ObtenerRevocacionVigenteAsync(Guid tenantTceId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Revocaciones.FirstOrDefault(r => r.TenantTceId == tenantTceId && r.EstaVigente));

        public void AgregarRevocacion(RevocacionLecturaTenantTce revocacion) => Revocaciones.Add(revocacion);
    }

    private sealed class QueryContextFalso(RepositorioFalso repositorio) : IConsentimientoLecturaQueryContext
    {
        public IQueryable<ConsentimientoLecturaDocumental> ConsentimientosLecturaDocumental =>
            new TestAsyncQueryable<ConsentimientoLecturaDocumental>(repositorio.Consentimientos.AsQueryable());

        public IQueryable<RevocacionLecturaTenantTce> RevocacionesLecturaTenantTce =>
            new TestAsyncQueryable<RevocacionLecturaTenantTce>(repositorio.Revocaciones.AsQueryable());

        public IQueryable<ConfirmacionTenantTce> ConfirmacionesTenantTce =>
            new TestAsyncQueryable<ConfirmacionTenantTce>(repositorio.Confirmaciones.AsQueryable());

        public IQueryable<AsignacionTrabajadorContratoAcceso> AsignacionesTrabajadorContratoAcceso =>
            new TestAsyncQueryable<AsignacionTrabajadorContratoAcceso>(repositorio.Asignaciones.AsQueryable());

        // AccesoLecturaInbound solo la escribe la base: aquí no hay ninguna.
        public IQueryable<AccesoLecturaInbound> AccesosLecturaInbound =>
            new TestAsyncQueryable<AccesoLecturaInbound>(new List<AccesoLecturaInbound>().AsQueryable());
    }

    private sealed class LectorFalso : ILectorContratosVinculadosTec
    {
        public List<ContratoVinculadoTecDto> Contratos { get; } = [];

        public Task<IReadOnlyList<ContratoVinculadoTecDto>> ContratosVinculadosAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ContratoVinculadoTecDto>>(Contratos);
    }

    /// <summary><see cref="CurrentUserServiceFalso"/> con el papel activo que decide la capacidad ParticipanteTec.</summary>
    private sealed class UsuarioConPapel(Guid? usuarioId, string? rol, PapelActivo papel)
        : CurrentUserServiceFalso(usuarioId, rol), ICurrentUserService
    {
        public Task<PapelActivo> ObtenerPapelActivoAsync() => Task.FromResult(papel);
    }

    private sealed class DirectorioFalso(IReadOnlyDictionary<Guid, string> nombres) : IDirectorioUsuariosService
    {
        public Task<Guid?> ObtenerTenantDeUsuarioAsync(Guid id, CancellationToken ct = default) => Task.FromResult<Guid?>(null);
        public Task<bool> EsVisibleEnTenantActualAsync(Guid id, CancellationToken ct = default) => Task.FromResult(true);
        public Task<IReadOnlyDictionary<Guid, string>> ObtenerNombresVisiblesAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyDictionary<Guid, string>>(nombres.Where(n => ids.Contains(n.Key)).ToDictionary());
        public Task<bool> EsCuentaActivaConRolAsync(Guid id, Guid tenant, string rol, CancellationToken ct = default) => Task.FromResult(false);
        public Task<IReadOnlyList<Guid>> ObtenerCuentasActivasConRolAsync(Guid tenant, string rol, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<Guid>>([]);
    }
}
