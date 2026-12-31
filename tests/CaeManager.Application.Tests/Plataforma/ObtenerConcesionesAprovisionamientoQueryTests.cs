using CaeManager.Application.Common;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Plataforma.Queries.ObtenerConcesionesAprovisionamiento;
using CaeManager.Application.Plataforma.Queries.ObtenerGestionAprovisionamiento;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Domain.Plataforma;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Plataforma;

public class ObtenerConcesionesAprovisionamientoQueryTests
{
    private readonly Guid _usuario = Guid.NewGuid();
    private readonly Guid _origen = Guid.NewGuid();
    private readonly Guid _objetivo = Guid.NewGuid();

    [Theory]
    [InlineData(CapacidadPrivilegio.ConcesionAdministrador)]
    [InlineData(CapacidadPrivilegio.RevocacionOperadorCaeExterno)]
    public async Task Las_concesiones_de_soporte_se_consultan_por_acto_y_sin_ampliar_los_permisos(
        CapacidadPrivilegio capacidad)
    {
        var ahora = DateTime.UtcNow;
        var propia = ConcesionPrivilegio.SobreTenants(_usuario, capacidad, [_objetivo],
            ahora.AddDays(-1), ahora.AddDays(1), concedidaPorUsuarioId: Guid.NewGuid());
        var ajena = ConcesionPrivilegio.SobreTenants(Guid.NewGuid(), capacidad, [_objetivo],
            ahora.AddDays(-1), ahora.AddDays(1), concedidaPorUsuarioId: Guid.NewGuid());
        var otra = ConcesionPrivilegio.SobreTenants(_usuario, CapacidadPrivilegio.Aprovisionamiento,
            [_objetivo], ahora.AddDays(-1), ahora.AddDays(1));
        var contexto = new Contexto([propia, ajena, otra], _objetivo);
        var actor = new ActorFijo(ActorAuditoria.Normal(_usuario));
        var usuario = new CurrentUserServiceFalso(_usuario, "Administrador", _origen, true);
        var tenant = new TenantFijo(_origen);
        var sesion = new SesionPrivilegiadaAusente();
        var apertura = new ObtenerConcesionesAprovisionamientoQueryHandler(contexto, actor, usuario, tenant, sesion);
        var consulta = new ObtenerConcesionesAprovisionamientoQuery { Capacidad = capacidad };
        var opciones = await apertura.Handle(consulta, CancellationToken.None);
        opciones.Should().ContainSingle().Which.ConcesionId.Should().Be(propia.Id);
        (await apertura.Handle(consulta with { Capacidad = CapacidadPrivilegio.SoporteLectura }, CancellationToken.None))
            .Should().BeNull();
        var gestion = new ObtenerGestionAprovisionamientoQueryHandler(contexto, actor, usuario, tenant, sesion,
            AutorizacionAdminPlataformaFalsa.SinNada());
        var datos = await gestion.Handle(new ObtenerGestionAprovisionamientoQuery { Capacidad = capacidad }, CancellationToken.None);
        datos!.Opciones.Should().BeNull();
        datos.Revocables.Should().ContainSingle().Which.ConcesionId.Should().Be(propia.Id);
        (await gestion.Handle(new ObtenerGestionAprovisionamientoQuery { Capacidad = CapacidadPrivilegio.SoporteLectura },
            CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task Solo_devuelve_los_objetivos_ajenos_cubiertos_por_concesiones_propias_vigentes_de_aprovisionamiento()
    {
        var ahora = DateTime.UtcNow;
        var otro = Guid.NewGuid();
        var propia = ConcesionPrivilegio.SobreTenants(_usuario, CapacidadPrivilegio.Aprovisionamiento,
            [_objetivo, otro, _origen], ahora.AddDays(-1), ahora.AddDays(1));
        var ajena = ConcesionPrivilegio.SobreTenants(Guid.NewGuid(), CapacidadPrivilegio.Aprovisionamiento,
            [_objetivo], ahora.AddDays(-1), ahora.AddDays(1), concedidaPorUsuarioId: _usuario);
        var caducada = ConcesionPrivilegio.SobreTenants(_usuario, CapacidadPrivilegio.Aprovisionamiento,
            [_objetivo], ahora.AddDays(-2), ahora.AddDays(-1));
        var futura = ConcesionPrivilegio.SobreTenants(_usuario, CapacidadPrivilegio.Aprovisionamiento,
            [_objetivo], ahora.AddDays(1), ahora.AddDays(2));
        var revocada = ConcesionPrivilegio.SobreTenants(_usuario, CapacidadPrivilegio.Aprovisionamiento,
            [_objetivo], ahora.AddDays(-1), ahora.AddDays(1));
        // El fin sigue en el futuro para aislar la comprobación del estado.
        revocada.Revocar(ahora.AddHours(1));
        var lectura = ConcesionPrivilegio.SobreTenants(_usuario, CapacidadPrivilegio.SoporteLectura,
            [_objetivo], ahora.AddDays(-1), ahora.AddDays(1));
        var contexto = new Contexto([propia, ajena, caducada, futura, revocada, lectura], _objetivo);

        var resultado = await ConsultarAsync(contexto, ActorAuditoria.Normal(_usuario));

        resultado.Should().Equal(
            new ConcesionAprovisionamientoDto(propia.Id, _objetivo, "Delta", propia.VigenciaHasta),
            new ConcesionAprovisionamientoDto(propia.Id, otro, "Norte", propia.VigenciaHasta));
    }

    [Fact]
    public async Task Sin_concesiones_devuelve_una_lista_vacia()
    {
        var resultado = await ConsultarAsync(new Contexto([], _objetivo), ActorAuditoria.Normal(_usuario));

        resultado.Should().NotBeNull().And.BeEmpty();
    }

    [Fact]
    public async Task Sin_actor_real_o_si_no_coincide_con_la_cuenta_no_consulta_el_catalogo()
    {
        (await ConsultarAsync(new Contexto(), ActorAuditoria.Normal(null))).Should().BeNull();
        (await ConsultarAsync(new Contexto(), ActorAuditoria.Normal(Guid.NewGuid()))).Should().BeNull();
    }

    [Fact]
    public async Task Con_actor_real_vacio_aunque_coincida_con_la_cuenta_no_consulta_el_catalogo()
    {
        var cuenta = new CurrentUserServiceFalso(Guid.Empty, tenantOrigenId: _origen);

        (await ConsultarAsync(new Contexto(), ActorAuditoria.Normal(Guid.Empty), usuario: cuenta)).Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Con_tenant_de_origen_nulo_o_vacio_no_consulta_el_catalogo(bool nulo)
    {
        var cuenta = new CurrentUserServiceFalso(_usuario, tenantOrigenId: nulo ? null : Guid.Empty);

        (await ConsultarAsync(new Contexto(), ActorAuditoria.Normal(_usuario), usuario: cuenta)).Should().BeNull();
    }

    [Fact]
    public async Task Con_impersonacion_operacion_delegada_o_sesion_privilegiada_no_consulta_el_catalogo()
    {
        var normal = ActorAuditoria.Normal(_usuario);
        (await ConsultarAsync(new Contexto(), normal with { UsuarioSimuladoId = Guid.NewGuid() })).Should().BeNull();
        (await ConsultarAsync(new Contexto(), normal with { Via = TipoViaAcceso.OperacionDelegada })).Should().BeNull();
        (await ConsultarAsync(new Contexto(), normal with { Via = TipoViaAcceso.SesionPrivilegiada })).Should().BeNull();
        (await ConsultarAsync(new Contexto(), normal, new ConSesionActiva(enCache: false))).Should().BeNull();
    }

    [Fact]
    public async Task Con_workspace_operativo_derivado_seleccionado_no_lista_concesiones_aunque_la_via_sea_normal()
    {
        var resultado = await ConsultarAsync(new Contexto(), ActorAuditoria.Normal(_usuario), tenant: new TenantFijo(_objetivo));

        resultado.Should().BeNull();
    }

    [Fact]
    public async Task Con_tenant_activo_nulo_no_consulta_el_catalogo()
    {
        var resultado = await ConsultarAsync(new Contexto(), ActorAuditoria.Normal(_usuario), tenant: new TenantFijo(null));

        resultado.Should().BeNull();
    }

    private Task<IReadOnlyList<ConcesionAprovisionamientoDto>?> ConsultarAsync(
        Contexto contexto, ActorAuditoria actor, ISesionPrivilegiadaActual? sesion = null,
        ICurrentUserService? usuario = null, ITenantActual? tenant = null) =>
        new ObtenerConcesionesAprovisionamientoQueryHandler(contexto, new ActorFijo(actor),
            usuario ?? new CurrentUserServiceFalso(_usuario, tenantOrigenId: _origen),
            tenant ?? new TenantFijo(_origen), sesion ?? new SesionPrivilegiadaAusente())
            .Handle(new ObtenerConcesionesAprovisionamientoQuery(), CancellationToken.None);

    [Fact]
    public async Task Solo_el_admin_global_lista_otras_cuentas_del_origen_y_organizaciones_ajenas()
    {
        var otra = Guid.NewGuid();
        var apta = new CuentaDePlataforma
        {
            Id = otra,
            TenantId = _origen,
            Nombre = "Otra",
            Activada = true,
            Rol = "GestorCae"
        };
        var pendiente = apta with { Id = Guid.NewGuid(), Nombre = "Pendiente", Activada = false };
        var ahora = DateTime.UtcNow;
        var concedida = ConcesionPrivilegio.SobreTenants(pendiente.Id, CapacidadPrivilegio.Aprovisionamiento,
            [_objetivo], ahora.AddDays(-1), ahora.AddDays(1), concedidaPorUsuarioId: _usuario);
        var contexto = new Contexto([concedida])
        {
            CuentasActivas = new TestAsyncQueryable<CuentaDePlataforma>(new[]
            {
                apta,
                apta with { Id = _usuario, Nombre = "Propia" },
                apta with { Id = Guid.NewGuid(), TenantId = _objetivo, Nombre = "Ajena" },
                pendiente,
                apta with { Id = Guid.NewGuid(), Rol = "Consulta" },
                apta with { Id = Guid.NewGuid(), Rol = "ControlAcceso" },
                apta with { Id = Guid.NewGuid(), Rol = null }
            }.AsQueryable()),
            OrganizacionesObjetivo = new TestAsyncQueryable<OrganizacionObjetivo>(new[]
            {
                new OrganizacionObjetivo { Id = _origen, Nombre = "Plataforma" },
                new OrganizacionObjetivo { Id = _objetivo, Nombre = "Delta" }
            }.AsQueryable())
        };

        var resultado = await GestionAsync(contexto);

        resultado!.Opciones!.Cuentas.Should().Equal(new CuentaBeneficiariaDto(otra, "Otra"));
        resultado.Opciones.Organizaciones.Should().ContainSingle().Which.Id.Should().Be(_objetivo);
        resultado.Revocables.Should().ContainSingle().Which.NombreBeneficiario.Should().Be("Pendiente");
    }

    [Fact]
    public async Task Admin_acotado_solo_ve_objetivos_propios_y_puede_revocar_las_vigentes_que_recibio_o_concedio()
    {
        var ahora = DateTime.UtcNow;
        var otro = Guid.NewGuid();
        ConcesionPrivilegio Crear(Guid cuenta, Guid concedente, int inicio = -1, int fin = 1,
            CapacidadPrivilegio capacidad = CapacidadPrivilegio.Aprovisionamiento) =>
            ConcesionPrivilegio.SobreTenants(cuenta, capacidad, [_objetivo],
                ahora.AddDays(inicio), ahora.AddDays(fin), concedidaPorUsuarioId: concedente);
        var propia = Crear(_usuario, otro);
        var concedida = Crear(otro, _usuario);
        var cerrada = Crear(_usuario, otro);
        cerrada.Revocar(ahora.AddMinutes(1));
        var contexto = new Contexto([propia, concedida, cerrada, Crear(otro, Guid.NewGuid()),
            Crear(otro, _usuario, -2, -1), Crear(_usuario, otro, 1, 2),
            Crear(_usuario, otro, capacidad: CapacidadPrivilegio.SoporteLectura)], _objetivo);
        var autoridad = AutorizacionAdminPlataformaFalsa.AcotadaA(_objetivo);

        var resultado = await GestionAsync(contexto, autorizacion: autoridad);

        autoridad.SeConsultoLoGlobal.Should().BeTrue();
        resultado!.Opciones.Should().BeNull();
        resultado.Revocables.Should().HaveCount(2);
        resultado.Revocables.Single(c => c.EsPropia).ConcesionId.Should().Be(propia.Id);
        resultado.Revocables.Single(c => c.ConcesionId == propia.Id).Organizaciones.Should().Be("Delta");
        resultado.Revocables.Single(c => c.ConcesionId == concedida.Id).Organizaciones.Should().BeNull();
        resultado.Revocables.Should().OnlyContain(c => c.NombreBeneficiario == null);
    }

    [Fact]
    public async Task Sin_admin_de_plataforma_distingue_dos_concesiones_propias_con_la_misma_vigencia_por_su_organizacion()
    {
        var ahora = DateTime.UtcNow;
        var delta = ConcesionPrivilegio.SobreTenants(_usuario, CapacidadPrivilegio.Aprovisionamiento,
            [_objetivo], ahora.AddDays(-1), ahora.AddDays(1));
        var norte = ConcesionPrivilegio.SobreTenants(_usuario, CapacidadPrivilegio.Aprovisionamiento,
            [Guid.NewGuid()], ahora.AddDays(-1), ahora.AddDays(1));

        var resultado = await GestionAsync(new Contexto([delta, norte], _objetivo),
            autorizacion: AutorizacionAdminPlataformaFalsa.SinNada());

        resultado!.Opciones.Should().BeNull();
        resultado.Revocables.Should().HaveCount(2);
        resultado.Revocables.Single(c => c.ConcesionId == delta.Id).Organizaciones.Should().Be("Delta");
        resultado.Revocables.Single(c => c.ConcesionId == norte.Id).Organizaciones.Should().Be("Norte");
        resultado.Revocables.Should().OnlyContain(c => c.NombreBeneficiario == null);
    }

    [Fact]
    public async Task La_gestion_rechaza_un_contexto_ajeno_impersonacion_operacion_delegada_y_sesion_activa_antes_de_leer()
    {
        var contexto = new Contexto();
        var normal = ActorAuditoria.Normal(_usuario);
        (await GestionAsync(contexto, tenant: _objetivo)).Should().BeNull();
        (await GestionAsync(contexto, normal with { UsuarioSimuladoId = Guid.NewGuid() })).Should().BeNull();
        (await GestionAsync(contexto, normal with { Via = TipoViaAcceso.OperacionDelegada })).Should().BeNull();
        (await GestionAsync(contexto, ActorAuditoria.Normal(Guid.NewGuid()))).Should().BeNull();
        (await GestionAsync(contexto, sesion: new ConSesionActiva(enCache: false))).Should().BeNull();
        (await GestionAsync(contexto, dobleFactor: false)).Should().BeNull();
        (await GestionAsync(contexto, rol: "Consulta")).Should().BeNull();
    }

    private Task<GestionAprovisionamientoDto?> GestionAsync(Contexto contexto, ActorAuditoria? actor = null,
        Guid? tenant = null, ISesionPrivilegiadaActual? sesion = null, IAutorizacionAdminPlataforma? autorizacion = null,
        bool dobleFactor = true, string rol = "Administrador") =>
        new ObtenerGestionAprovisionamientoQueryHandler(contexto, new ActorFijo(actor ?? ActorAuditoria.Normal(_usuario)),
            new CurrentUserServiceFalso(_usuario, rol, _origen, dobleFactor), new TenantFijo(tenant ?? _origen),
            sesion ?? new SesionPrivilegiadaAusente(), autorizacion ?? AutorizacionAdminPlataformaFalsa.Global())
            .Handle(new ObtenerGestionAprovisionamientoQuery(), CancellationToken.None);

    private sealed record TenantFijo(Guid? TenantId) : ITenantActual;

    private sealed class ActorFijo(ActorAuditoria actor) : IActorAuditoria
    {
        public Task<ActorAuditoria> ObtenerAsync() => Task.FromResult(actor);
        public ActorAuditoria? ObtenerSiYaEstaResuelto() => actor;
    }

    private sealed class ConSesionActiva(bool enCache = true) : ISesionPrivilegiadaActual
    {
        private readonly SesionPrivilegiadaActiva _sesion = new(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), CapacidadPrivilegio.SoporteLectura, null);

        public Task<SesionPrivilegiadaActiva?> ObtenerAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<SesionPrivilegiadaActiva?>(enCache ? _sesion : null);

        public Task<SesionPrivilegiadaActiva?> RevalidarAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<SesionPrivilegiadaActiva?>(_sesion);
    }

    internal sealed class Contexto(ConcesionPrivilegio[]? datos = null, Guid delta = default)
        : IConcesionesAprovisionamientoQueryContext
    {
        private ConcesionPrivilegio[] Filas => datos ?? throw new InvalidOperationException("No se debe consultar.");

        public IQueryable<ConcesionPrivilegio> ConcesionesPrivilegio =>
            new TestAsyncQueryable<ConcesionPrivilegio>(Filas.AsQueryable());

        public IQueryable<CuentaDePlataforma> CuentasActivas { get; init; } = null!;
        public Task<Dictionary<Guid, string>> NombresDeBeneficiariosAsync(
            Guid tenantOrigenId, Guid[] beneficiarios, CancellationToken cancellationToken) =>
            Task.FromResult(CuentasActivas.Where(c => c.TenantId == tenantOrigenId && beneficiarios.Contains(c.Id))
                .ToDictionary(c => c.Id, c => c.Nombre));

        public IQueryable<OrganizacionObjetivo> OrganizacionesObjetivo { get; init; } = null!;
        public IQueryable<ObjetivoDeConcesion> ObjetivosDeConcesion =>
            new TestAsyncQueryable<ObjetivoDeConcesion>(Filas.SelectMany(c => c.TenantsAlcanzados.Select(t => new ObjetivoDeConcesion
            {
                ConcesionId = c.Id,
                TenantObjetivoId = t.TenantId,
                Nombre = t.TenantId == delta ? "Delta" : "Norte"
            })).AsQueryable());

        public IQueryable<EstadoBootstrapPlataforma> EstadoBootstrapPlataforma => throw new NotSupportedException();
        public IQueryable<SesionPrivilegiada> SesionesPrivilegiadas => throw new NotSupportedException();
        public IQueryable<TenantAlcanzadoPorConcesion> TenantsAlcanzadosPorConcesion => throw new NotSupportedException();
    }
}
