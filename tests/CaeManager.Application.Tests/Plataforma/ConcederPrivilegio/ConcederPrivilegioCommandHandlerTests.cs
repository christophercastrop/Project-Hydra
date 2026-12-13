using CaeManager.Application.Common;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Plataforma.Commands.ConcederPrivilegio;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Domain.Plataforma;
using FluentAssertions;

namespace CaeManager.Application.Tests.Plataforma.ConcederPrivilegio;

/// <summary>Doble mínimo de <see cref="IPlataformaWriter"/>: solo captura lo que se le añade.</summary>
public class PlataformaWriterFalso : IPlataformaWriter
{
    public SesionPrivilegiada? SesionAnadida { get; private set; }
    public ConcesionPrivilegio? ConcesionAnadida { get; private set; }

    public void AnadirSesion(SesionPrivilegiada sesion) => SesionAnadida = sesion;
    public void AnadirConcesion(ConcesionPrivilegio concesion) => ConcesionAnadida = concesion;

    public List<RegistroAuditoriaPlataforma> RegistrosAnadidos { get; } = [];
    public void AnadirRegistroAuditoria(RegistroAuditoriaPlataforma registro) => RegistrosAnadidos.Add(registro);
}

/// <summary>Directorio que solo sabe el Tenant de cada cuenta; null si no la ve.</summary>
public class DirectorioTenantDeCuenta(IReadOnlyDictionary<Guid, Guid> tenantPorCuenta) : IDirectorioUsuariosService
{
    public Task<bool> EsVisibleEnTenantActualAsync(Guid usuarioId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<Guid?> ObtenerTenantDeUsuarioAsync(Guid usuarioId, CancellationToken cancellationToken = default) =>
        Task.FromResult<Guid?>(tenantPorCuenta.TryGetValue(usuarioId, out var tenant) ? tenant : null);

    public Task<IReadOnlyDictionary<Guid, string>> ObtenerNombresVisiblesAsync(
        IReadOnlyCollection<Guid> usuarioIds, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<bool> EsCuentaActivaConRolAsync(
        Guid usuarioId, Guid tenantId, string rol, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<IReadOnlyList<Guid>> ObtenerCuentasActivasConRolAsync(
        Guid tenantId, string rol, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();
}

public class ConcederPrivilegioCommandHandlerTests
{
    private static readonly Guid Concedente = Guid.NewGuid();
    private static readonly Guid Beneficiario = Guid.NewGuid();
    private static readonly Guid TenantObjetivo = Guid.NewGuid();
    private static readonly Guid TenantDelConcedente = Guid.NewGuid();

    private static ConcederPrivilegioCommand Comando(
        Guid? beneficiario = null, Guid? tenant = null,
        CapacidadPrivilegio capacidad = CapacidadPrivilegio.Aprovisionamiento) =>
        new(beneficiario ?? Beneficiario, tenant ?? TenantObjetivo, DiasDeVigencia: 30,
            Motivo: "Aprovisionamiento inicial de Refrielectric", Capacidad: capacidad);

    private static ConcederPrivilegioCommandHandler Handler(
        out PlataformaWriterFalso writer,
        out UnitOfWorkFalso unitOfWork,
        bool dobleFactor = true,
        AutorizacionAdminPlataformaFalsa? autorizacion = null,
        Guid? tenantOrigenConcedente = null,
        IReadOnlyDictionary<Guid, Guid>? tenantPorCuenta = null,
        bool activada = true, string? rol = "GestorCae")
    {
        writer = new PlataformaWriterFalso();
        unitOfWork = new UnitOfWorkFalso();
        var currentUser = new CurrentUserServiceFalso(
            usuarioId: Concedente, tenantOrigenId: tenantOrigenConcedente ?? TenantDelConcedente,
            tieneDobleFactorActivo: dobleFactor);
        // Por defecto el beneficiario es de la casa del concedente.
        var directorio = new DirectorioTenantDeCuenta(
            tenantPorCuenta ?? new Dictionary<Guid, Guid> { [Beneficiario] = TenantDelConcedente });

        var cuenta = new CuentaDePlataforma
        {
            Id = Beneficiario,
            TenantId = TenantDelConcedente,
            Nombre = "Eva",
            Activada = activada,
            Rol = rol
        };
        var contexto = new ObtenerConcesionesAprovisionamientoQueryTests.Contexto
        {
            CuentasActivas = new TestAsyncQueryable<CuentaDePlataforma>(new[]
            {
                cuenta, cuenta with { Id = Guid.NewGuid(), Activada = true, Rol = "Administrador" }
            }.AsQueryable())
        };
        return new ConcederPrivilegioCommandHandler(
            writer, autorizacion ?? AutorizacionAdminPlataformaFalsa.AcotadaA(TenantObjetivo), currentUser,
            directorio, contexto, unitOfWork);
    }

    [Theory]
    [InlineData(false, "Administrador")]
    [InlineData(true, "Consulta")]
    [InlineData(true, "ControlAcceso")]
    [InlineData(true, null)]
    public async Task Aprovisionamiento_exige_activacion_y_rol_de_escritura_del_beneficiario(bool activada, string? rol)
    {
        var handler = Handler(out var writer, out var unidad, activada: activada, rol: rol);

        var resultado = await handler.Handle(Comando(), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("ConcesionPrivilegio.CuentaNoApta");
        writer.ConcesionAnadida.Should().BeNull();
        unidad.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task El_requisito_de_activacion_y_rol_se_limita_a_Aprovisionamiento()
    {
        foreach (var capacidad in ConcederPrivilegioCommand.CapacidadesConcedibles.Except([CapacidadPrivilegio.Aprovisionamiento]))
        {
            var handler = Handler(out _, out _, activada: false, rol: "Consulta");

            var resultado = await handler.Handle(Comando(capacidad: capacidad), CancellationToken.None);

            resultado.EsExitoso.Should().BeTrue(capacidad.ToString());
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(37)]
    public async Task La_vigencia_de_la_concesion_depende_de_los_dias_solicitados(int dias)
    {
        var handler = Handler(out var writer, out _);

        var resultado = await handler.Handle(Comando() with { DiasDeVigencia = dias }, CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        var concesion = writer.ConcesionAnadida!;
        concesion.VigenciaHasta.Should().Be(concesion.VigenciaDesde.AddDays(dias));
    }

    /// <summary>
    /// No puede haber un valor que el validador acepte y el dominio rechace: el
    /// comando en el tope pasa la validación y el manejador, con su reloj real,
    /// crea la concesión sin salirse del tope por ningún tick.
    /// </summary>
    [Fact]
    public async Task El_tope_que_acepta_el_validador_tambien_lo_acepta_el_dominio()
    {
        var comando = Comando() with { DiasDeVigencia = ConcesionPrivilegio.MaximoDiasDeVigencia };
        new ConcederPrivilegioCommandValidator().Validate(comando).IsValid.Should().BeTrue();
        var handler = Handler(out var writer, out _);

        var resultado = await handler.Handle(comando, CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        var concesion = writer.ConcesionAnadida!;
        (concesion.VigenciaHasta!.Value - concesion.VigenciaDesde).Should()
            .Be(TimeSpan.FromDays(ConcesionPrivilegio.MaximoDiasDeVigencia));
    }

    /// <summary>
    /// Toda capacidad que abre una Sesión Privilegiada exige que el beneficiario
    /// sea un Actor de Plataforma TALVEG (cuenta del Tenant de origen de quien
    /// concede). Aprovisionamiento no lo exigía antes: se podía conceder a una
    /// cuenta de un Tenant cliente, que después abriría una Sesión Privilegiada.
    /// </summary>
    [Theory]
    [InlineData(CapacidadPrivilegio.Aprovisionamiento)]
    [InlineData(CapacidadPrivilegio.RestablecimientoSegundoFactor)]
    public async Task Rechaza_una_capacidad_que_abre_sesion_a_una_cuenta_de_otro_Tenant(CapacidadPrivilegio capacidad)
    {
        var handler = Handler(out var writer, out var unitOfWork,
            tenantPorCuenta: new Dictionary<Guid, Guid> { [Beneficiario] = TenantObjetivo });

        var resultado = await handler.Handle(Comando(capacidad: capacidad), CancellationToken.None);

        resultado.Error!.Codigo.Should().Be("ConcesionPrivilegio.BeneficiarioNoEsDePlataforma");
        writer.ConcesionAnadida.Should().BeNull();
        unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Theory]
    [InlineData(CapacidadPrivilegio.Aprovisionamiento)]
    [InlineData(CapacidadPrivilegio.RestablecimientoSegundoFactor)]
    public async Task Rechaza_una_capacidad_que_abre_sesion_a_una_cuenta_que_no_se_ve(CapacidadPrivilegio capacidad)
    {
        var handler = Handler(out var writer, out var unitOfWork, tenantPorCuenta: new Dictionary<Guid, Guid>());

        var resultado = await handler.Handle(Comando(capacidad: capacidad), CancellationToken.None);

        resultado.Error!.Codigo.Should().Be("ConcesionPrivilegio.BeneficiarioNoEsDePlataforma");
        writer.ConcesionAnadida.Should().BeNull();
        unitOfWork.VecesGuardado.Should().Be(0);
    }

    /// <summary>
    /// Ata la lista de concedibles a la de apertura: si mañana entra una
    /// capacidad concedible que NO abre sesión, el control de beneficiario deja
    /// de cubrirla y este test obliga a decidir a propósito si lo necesita.
    /// </summary>
    [Fact]
    public void Toda_capacidad_concedible_abre_sesion_y_por_tanto_pasa_por_el_control_de_beneficiario()
    {
        ConcederPrivilegioCommand.CapacidadesConcedibles
            .Should().OnlyContain(c => CapacidadesQuePuedenAbrirSesion.Admite(c));
    }

    [Fact]
    public async Task Concede_Aprovisionamiento_cuando_el_concedente_tiene_AdminPlataforma_sobre_el_tenant()
    {
        var handler = Handler(out var writer, out var unitOfWork);

        var resultado = await handler.Handle(Comando(), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        writer.ConcesionAnadida.Should().NotBeNull();
        writer.ConcesionAnadida!.UsuarioPlataformaId.Should().Be(Beneficiario);
        writer.ConcesionAnadida.Capacidad.Should().Be(CapacidadPrivilegio.Aprovisionamiento);
        writer.ConcesionAnadida.ConcedidaPorUsuarioId.Should().Be(Concedente);
        writer.ConcesionAnadida.EsAlcanceGlobal.Should().BeFalse();
        unitOfWork.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public async Task Concede_RestablecimientoSegundoFactor_acotado_al_tenant_objetivo()
    {
        var handler = Handler(out var writer, out _);

        var resultado = await handler.Handle(
            Comando(capacidad: CapacidadPrivilegio.RestablecimientoSegundoFactor), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        writer.ConcesionAnadida!.Capacidad.Should().Be(CapacidadPrivilegio.RestablecimientoSegundoFactor,
            "la capacidad concedida es la pedida, no Aprovisionamiento fijo");
        writer.ConcesionAnadida.EsAlcanceGlobal.Should().BeFalse();
        writer.ConcesionAnadida.CubreEn(TenantObjetivo, DateTime.UtcNow).Should().BeTrue();
        writer.ConcesionAnadida.ConcedidaPorUsuarioId.Should().Be(Concedente);
    }

    [Fact]
    public async Task Rechaza_si_el_beneficiario_es_el_propio_concedente()
    {
        var handler = Handler(out var writer, out _);

        var resultado = await handler.Handle(Comando(beneficiario: Concedente), CancellationToken.None);

        resultado.EsExitoso.Should().BeFalse();
        resultado.Error!.Codigo.Should().Be("ConcesionPrivilegio.BeneficiarioEsConcedente");
        writer.ConcesionAnadida.Should().BeNull();
    }

    [Fact]
    public async Task Rechaza_sin_doble_factor()
    {
        var handler = Handler(out var writer, out _, dobleFactor: false);

        var resultado = await handler.Handle(Comando(), CancellationToken.None);

        resultado.EsExitoso.Should().BeFalse();
        resultado.Error!.Codigo.Should().Be("ConcesionPrivilegio.SinDobleFactor");
        writer.ConcesionAnadida.Should().BeNull();
    }

    [Fact]
    public async Task Rechaza_si_el_concedente_no_tiene_AdminPlataforma_sobre_ese_tenant()
    {
        var handler = Handler(out var writer, out _, autorizacion: AutorizacionAdminPlataformaFalsa.SinNada());

        var resultado = await handler.Handle(Comando(), CancellationToken.None);

        resultado.EsExitoso.Should().BeFalse();
        resultado.Error!.Codigo.Should().Be("ConcesionPrivilegio.NoAutorizado");
        writer.ConcesionAnadida.Should().BeNull();
    }

    [Fact]
    public async Task Rechaza_si_el_concedente_solo_tiene_AdminPlataforma_sobre_otro_tenant()
    {
        var otroTenant = Guid.NewGuid();
        var handler = Handler(out var writer, out _, autorizacion: AutorizacionAdminPlataformaFalsa.AcotadaA(otroTenant));

        var resultado = await handler.Handle(Comando(), CancellationToken.None);

        resultado.EsExitoso.Should().BeFalse();
        resultado.Error!.Codigo.Should().Be("ConcesionPrivilegio.NoAutorizado");
        writer.ConcesionAnadida.Should().BeNull();
    }

    [Fact]
    public async Task Rechaza_si_el_tenant_objetivo_es_el_del_propio_concedente()
    {
        var handler = Handler(
            out var writer, out _,
            autorizacion: AutorizacionAdminPlataformaFalsa.AcotadaA(TenantDelConcedente),
            tenantOrigenConcedente: TenantDelConcedente);

        var resultado = await handler.Handle(Comando(tenant: TenantDelConcedente), CancellationToken.None);

        resultado.EsExitoso.Should().BeFalse();
        resultado.Error!.Codigo.Should().Be("ConcesionPrivilegio.TenantPropio");
        writer.ConcesionAnadida.Should().BeNull();
    }

    [Fact]
    public async Task Concesion_global_del_concedente_tambien_autoriza()
    {
        var handler = Handler(out var writer, out _, autorizacion: AutorizacionAdminPlataformaFalsa.Global());

        var resultado = await handler.Handle(Comando(), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        writer.ConcesionAnadida.Should().NotBeNull();
    }
}
