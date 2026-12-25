using CaeManager.Application.Comercial.LineaOutbound;
using CaeManager.Application.Common;
using CaeManager.Application.Dashboard.TarifasOperadorCae;
using CaeManager.Application.Operaciones;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Comercial;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Domain.Dashboard;
using CaeManager.Domain.Operaciones;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Dashboard;

/// <summary>
/// Fijar las tarifas de una Empresa gestionada es todo o nada: los conceptos van en un comando con un único guardado, y
/// ninguna denegación deja una versión añadida. La base y su RLS se prueban en <c>TarifasOperadorCaeRlsTests</c>.
/// D3 (F-6): sin línea Outbound vigente, el Tenant TEC participante no es Operador CAE y no fija tarifas. La tarifa es del
/// Tenant de origen del Operador CAE (la escribe con <c>AmbitoTenantExplicito</c> en él), así que el límite decide por ese
/// Tenant y no por el Tenant activo de la sesión, que puede ser el Workspace operativo derivado de un Tenant beneficiario.
/// En el primer caso el Tenant beneficiario de la tarifa está abierto y en el segundo cerrado, así que decidir por él, o por
/// un Tenant activo que sea su Workspace operativo derivado, da el resultado contrario y pone el test en rojo.
/// </summary>
public class FijarTarifasOperadorCaeCommandTests
{
    private static readonly Guid Operador = Guid.NewGuid();
    private static readonly Guid Beneficiario = Guid.NewGuid();

    private static FijarTarifasOperadorCaeCommand Tarifa() =>
        new(Beneficiario, "EUR", [new(ConceptoTarifaOperadorCae.CentroNuevo, 25m, Activa: true)]);

    private static FijarTarifasOperadorCaeCommand TresConceptos(decimal precioDeLaObra = 120m, Guid? empresa = null) =>
        new(empresa ?? Beneficiario, "EUR",
        [
            new(ConceptoTarifaOperadorCae.VisitaTrabajadorExtranjero, 40m, Activa: true),
            new(ConceptoTarifaOperadorCae.CentroNuevo, 25m, Activa: true),
            new(ConceptoTarifaOperadorCae.ObraNueva, precioDeLaObra, Activa: false),
        ]);

    private static readonly OutboundCerradoTenantTecFijo Abierto = new(_ => false);

    [Fact]
    public async Task Los_tres_conceptos_se_guardan_juntos_con_el_mismo_instante_y_un_solo_guardado()
    {
        var tarifas = new TarifasFalsas();
        var unidad = new UnitOfWorkFalso();

        var resultado = await Handler(tarifas, unidad, Abierto).Handle(TresConceptos(), default);

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Mensaje : "");
        tarifas.Agregadas.Select(t => (t.Concepto, t.PrecioUnitario, t.Activa)).Should().Equal(
            (ConceptoTarifaOperadorCae.VisitaTrabajadorExtranjero, 40m, true),
            (ConceptoTarifaOperadorCae.CentroNuevo, 25m, true),
            (ConceptoTarifaOperadorCae.ObraNueva, 120m, false));
        tarifas.Agregadas.Should().OnlyContain(t => t.PropietarioTenantId == Beneficiario && t.MonedaIso == "EUR");
        tarifas.Agregadas.Select(t => t.VigenteDesdeUtc).Distinct().Should().ContainSingle();
        unidad.VecesGuardado.Should().Be(1, "todo o nada: un único guardado para los tres");
    }

    [Fact]
    public async Task Si_un_concepto_no_vale_no_se_añade_ni_se_guarda_ninguno()
    {
        var tarifas = new TarifasFalsas();
        var unidad = new UnitOfWorkFalso();

        var guardar = () => Handler(tarifas, unidad, Abierto).Handle(TresConceptos(precioDeLaObra: -1m), default);

        await guardar.Should().ThrowAsync<ArgumentException>();
        tarifas.Agregadas.Should().BeEmpty("el tercer concepto no vale y los dos primeros no se quedan a medias");
        unidad.VecesGuardado.Should().Be(0);
    }

    [Theory]
    [InlineData("GestorCae")]
    [InlineData("CoordinadorCae")]
    [InlineData(null)]
    public async Task Sin_el_rol_que_gestiona_las_tarifas_no_se_guarda_ningun_concepto(string? rol)
    {
        var tarifas = new TarifasFalsas();
        var unidad = new UnitOfWorkFalso();

        var resultado = await Handler(tarifas, unidad, Abierto, rol).Handle(TresConceptos(), default);

        resultado.Error.Should().Be(AutorizacionTarifasOperadorCae.SinPermiso);
        tarifas.Agregadas.Should().BeEmpty();
        unidad.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Sobre_un_Tenant_que_el_Operador_CAE_no_gestiona_no_se_guarda_ningun_concepto()
    {
        var tarifas = new TarifasFalsas();
        var unidad = new UnitOfWorkFalso();

        var resultado = await Handler(tarifas, unidad, Abierto).Handle(TresConceptos(empresa: Guid.NewGuid()), default);

        resultado.Error.Should().Be(AutorizacionTarifasOperadorCae.EmpresaNoGestionada);
        tarifas.Agregadas.Should().BeEmpty();
        unidad.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public void El_validador_mira_cada_concepto_y_la_lista_entera()
    {
        var validador = new FijarTarifasOperadorCaeCommandValidator();

        validador.Validate(TresConceptos()).IsValid.Should().BeTrue();
        validador.Validate(TresConceptos(precioDeLaObra: -1m)).IsValid.Should().BeFalse();
        validador.Validate(TresConceptos(precioDeLaObra: 1_000_000m)).IsValid.Should().BeFalse();
        validador.Validate(TresConceptos(precioDeLaObra: 1.234m)).Errors.Should().ContainSingle()
            .Which.ErrorMessage.Should().Be("El precio lleva como mucho dos decimales.");
        validador.Validate(TresConceptos(empresa: Guid.Empty)).IsValid.Should().BeFalse();
        validador.Validate(TresConceptos() with { MonedaIso = "EURO" }).IsValid.Should().BeFalse();
        validador.Validate(TresConceptos() with { Conceptos = [] }).IsValid.Should().BeFalse("un guardado sin conceptos no fija nada");
        validador.Validate(TresConceptos() with { Conceptos = [new((ConceptoTarifaOperadorCae)99, 1m, true)] }).IsValid.Should().BeFalse();
        validador.Validate(TresConceptos() with
        {
            Conceptos = [new(ConceptoTarifaOperadorCae.ObraNueva, 1m, true), new(ConceptoTarifaOperadorCae.ObraNueva, 2m, true)],
        }).IsValid.Should().BeFalse("dos versiones del mismo concepto en el mismo instante no dicen cuál vale");
    }

    [Fact]
    public async Task Con_el_Tenant_de_origen_del_Operador_CAE_cerrado_no_se_fija_la_tarifa_aunque_el_Tenant_beneficiario_este_abierto()
    {
        var tarifas = new TarifasFalsas();
        var unidad = new UnitOfWorkFalso();
        var outbound = new OutboundCerradoTenantTecFijo(t => t == Operador);

        var resultado = await Handler(tarifas, unidad, outbound).Handle(Tarifa(), default);

        resultado.Error.Should().Be(ErroresLimiteTenantTec.OutboundCerrado);
        tarifas.Agregadas.Should().BeEmpty();
        unidad.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Con_el_Tenant_de_origen_del_Operador_CAE_abierto_se_fija_aunque_el_Tenant_beneficiario_este_cerrado()
    {
        var tarifas = new TarifasFalsas();
        var unidad = new UnitOfWorkFalso();
        var outbound = new OutboundCerradoTenantTecFijo(t => t == Beneficiario);

        var resultado = await Handler(tarifas, unidad, outbound).Handle(Tarifa(), default);

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Mensaje : "");
        tarifas.Agregadas.Should().ContainSingle().Which.PropietarioTenantId.Should().Be(Beneficiario);
        unidad.VecesGuardado.Should().Be(1);
    }

    private static FijarTarifasOperadorCaeCommandHandler Handler(
        TarifasFalsas tarifas, UnitOfWorkFalso unidad, OutboundCerradoTenantTecFijo outbound, string? rol = "Administrador")
    {
        var ahora = DateTime.UtcNow;
        var operacion = AsignacionOperacion.Externa(
            Beneficiario, Operador, ServicioCae.Outbound, AmbitoAsignacion.Universal, ahora.AddDays(-30), null, ahora);
        return new FijarTarifasOperadorCaeCommandHandler(
            new UsuarioFalso(Operador, rol), tarifas, new OperacionesFalsas([operacion]), unidad, TimeProvider.System, outbound);
    }

    private sealed class UsuarioFalso(Guid origen, string? rol) : ICurrentUserService
    {
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult(rol);
        public Task<string?> ObtenerRolOrigenAsync() => ObtenerRolEfectivoAsync();
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(origen);
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
    }

    private sealed class TarifasFalsas : ITarifasOperadorCaeContext
    {
        public List<TarifaOperadorCae> Agregadas { get; } = [];
        public IQueryable<TarifaOperadorCae> TarifasOperadorCae => new TestAsyncQueryable<TarifaOperadorCae>(Agregadas.AsQueryable());
        public void Agregar(TarifaOperadorCae tarifa) => Agregadas.Add(tarifa);
    }

    private sealed class OperacionesFalsas(IReadOnlyList<AsignacionOperacion> asignaciones) : IOperacionesQueryContext
    {
        private readonly List<CaeManager.Domain.Tenants.DelegacionTenant> _amparoPorDefecto = [];
        public IQueryable<AsignacionOperacion> AsignacionesOperacion => new TestAsyncQueryable<AsignacionOperacion>(asignaciones.AsQueryable());
        public IQueryable<CaeManager.Domain.Tenants.DelegacionTenant> DelegacionesTenant =>
            OperacionesEnMemoria.AmparoPorDefecto(asignaciones, _amparoPorDefecto);
        public IQueryable<Guid> TenantsSuspendidosIds => new List<Guid>().AsQueryable();
        public IQueryable<AsignacionCartera> AsignacionesCartera => new TestAsyncQueryable<AsignacionCartera>(new List<AsignacionCartera>().AsQueryable());
    }
}
