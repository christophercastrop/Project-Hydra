using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.DarDeAltaEmpresaContratista;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerEmpresasContratistas;
using CaeManager.Application.Tests.Documentos;
using EmpresaRepositorioFalso = CaeManager.Application.Tests.Clientes.EmpresaRepositorioFalso;
using UnitOfWorkFalso = CaeManager.Application.Tests.Clientes.UnitOfWorkFalso;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.RelacionesEmpresariales;
using AlcanceDatosServiceFalso = CaeManager.Application.Tests.Clientes.AlcanceDatosServiceFalso;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

/// <summary>
/// Alta mínima de una Empresa contratista (B-06) y el selector del paso 1 del alta de un contrato de acceso. Q-2: un CIF que
/// ya es de una Empresa contraparte del mismo Tenant se reutiliza; uno de otro Tenant no se ve ni se reutiliza. Aquí el
/// Tenant lo simula el repositorio falso (<see cref="EmpresaRepositorioFalso.TenantPropietarioId"/>), igual que la consulta
/// real por los índices únicos; el aislamiento de verdad (filtro de EF y RLS bajo <c>cae_app_runtime</c>) lo prueba
/// <c>AltaEmpresaContratistaBajoRuntimeTests</c> de IntegrationTests.
/// </summary>
public class DarDeAltaEmpresaContratistaCommandTests
{
    private const string CifLibre = "B10380186";
    private const string CifContraparte = "B10380194";
    private const string CifPropia = "B10380202";

    private readonly Guid _tenant = Guid.NewGuid();
    private readonly EmpresaRepositorioFalso _repositorio = new();
    private readonly UnitOfWorkFalso _unitOfWork = new();
    private readonly EmpresasQueryContextFalso _contexto = new();
    private readonly ContratosAccesoQueryContextFalso _contratos = new();

    public DarDeAltaEmpresaContratistaCommandTests() => _repositorio.TenantPropietarioId = _tenant;

    [Theory]
    [InlineData(null, "No tiene SPA", "Cnae")]
    [InlineData("  ", "Prevención Norte", "Cnae")]
    [InlineData("99.999", "No tiene SPA", "Cnae")]
    [InlineData("43.21", null, "OrganizacionSpa")]
    [InlineData("43.21", "  ", "OrganizacionSpa")]
    public async Task Rechaza_datos_de_alta_incompletos_antes_de_agregar(string? cnae, string? prevencion, string campo)
    {
        var comando = new DarDeAltaEmpresaContratistaCommand(CifLibre, "Montajes S.L.", cnae, prevencion);
        new DarDeAltaEmpresaContratistaCommandValidator().Validate(comando).Errors.Should().Contain(e => e.PropertyName == campo);

        var resultado = await Handler().Handle(comando, CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Empresa.DatosAlta");
        _repositorio.Empresas.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task El_alta_guarda_la_actividad_y_el_SPA_de_la_Empresa_nueva()
    {
        var resultado = await Handler().Handle(new DarDeAltaEmpresaContratistaCommand(
            CifLibre, "Montajes Moncayo S.L.", "43.21", DarDeAltaEmpresaContratistaCommand.SinSpa), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        var empresa = _repositorio.Empresas.Single();
        empresa.Cnae.Should().Be("43.21");
        empresa.OrganizacionSpa.Should().Be(DarDeAltaEmpresaContratistaCommand.SinSpa);
        empresa.EsPropia.Should().BeFalse();
    }

    [Fact]
    public async Task Un_CIF_que_ya_existe_no_cambia_la_actividad_ni_el_SPA()
    {
        var existente = Sembrar(Empresa.CrearComoContraparte("Montajes Moncayo S.L.", CifContraparte, "43.21"));

        var resultado = await Handler().Handle(new DarDeAltaEmpresaContratistaCommand(
            CifContraparte, "Otro nombre", "81.21", "Otro SPA"), CancellationToken.None);

        resultado.Valor.Reutilizada.Should().BeTrue();
        existente.Cnae.Should().Be("43.21");
        existente.OrganizacionSpa.Should().BeNull();
    }

    [Fact]
    public void El_validador_rechaza_una_actividad_fuera_de_la_CNAE() =>
        new DarDeAltaEmpresaContratistaCommandValidator()
            .Validate(new DarDeAltaEmpresaContratistaCommand(CifLibre, "Montajes Moncayo S.L.", "99.999", "No tiene SPA"))
            .IsValid.Should().BeFalse();

    /// <summary>Quien mira, con el papel con el que opera el Tenant activo (B-02b); por defecto, su propio Tenant de origen.</summary>
    private sealed class Usuario(PapelActivo papel) : ICurrentUserService
    {
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>("GestorCae");
        public Task<string?> ObtenerRolOrigenAsync() => Task.FromResult<string?>("GestorCae");
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
        public Task<PapelActivo> ObtenerPapelActivoAsync() => Task.FromResult(papel);
    }

    private static void FijarTenant(Empresa empresa, Guid tenantId) =>
        typeof(EntidadConTenant).GetProperty(nameof(Empresa.TenantId))!.SetValue(empresa, tenantId);

    private Empresa Sembrar(Empresa empresa, Guid? tenantId = null)
    {
        FijarTenant(empresa, tenantId ?? _tenant);
        _repositorio.Empresas.Add(empresa);
        return empresa;
    }

    private DarDeAltaEmpresaContratistaCommandHandler Handler(
        IAutorizacionInbound? autorizacion = null, IAlcanceDatosService? alcance = null, IUnitOfWork? unitOfWork = null,
        PapelActivo papel = PapelActivo.TenantDeOrigen) =>
        new(_repositorio, unitOfWork ?? _unitOfWork, autorizacion ?? new AutorizacionInboundQuePermite(), _contexto, _contratos,
            alcance ?? new AlcanceDatosServiceFalso(), new Usuario(papel));

    private ObtenerEmpresasContratistasQueryHandler Selector(
        EmpresasQueryContextFalso contexto, IAlcanceDatosService alcance, IAutorizacionInbound? autorizacion = null,
        PapelActivo papel = PapelActivo.TenantDeOrigen) =>
        new(contexto, _contratos, autorizacion ?? new AutorizacionInboundQuePermite(), alcance, new Usuario(papel),
            new Configuracion.TenantActualFijo(_tenant));

    [Fact]
    public async Task Con_un_CIF_nuevo_crea_una_Empresa_contraparte_sin_rol_y_la_devuelve()
    {
        var resultado = await Handler().Handle(new DarDeAltaEmpresaContratistaCommand(CifLibre, "Montajes Moncayo S.L.", "43.21", "No tiene SPA"), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        var creada = _repositorio.Empresas.Should().ContainSingle().Subject;
        resultado.Valor.Should().Be(new EmpresaContratistaDadaDeAlta(creada.Id, "Montajes Moncayo S.L.", CifLibre, Reutilizada: false));
        creada.EsPropia.Should().BeFalse("una Empresa contratista no es la Empresa propia del Tenant ni cuenta para D-P11");
        creada.EsCritico.Should().BeNull("no nace como Cliente empresarial de Outbound");
        creada.NivelServicio.Should().BeNull("no nace como Subcontrata de Outbound");
        _unitOfWork.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public async Task Con_el_CIF_de_una_Empresa_contraparte_del_mismo_Tenant_la_reutiliza_sin_crear_ni_cambiar_nada()
    {
        var existente = Sembrar(Empresa.CrearComoSubcontrata("Excavaciones Ebro S.L.", CifContraparte, "Gestionada"));

        var resultado = await Handler().Handle(
            new DarDeAltaEmpresaContratistaCommand(" b10380194 ", "Otro nombre escrito a mano", "43.21", "No tiene SPA"), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Should().Be(new EmpresaContratistaDadaDeAlta(existente.Id, "Excavaciones Ebro S.L.", CifContraparte, Reutilizada: true));
        existente.RazonSocial.Should().Be("Excavaciones Ebro S.L.", "la razón social escrita no reescribe la Empresa que ya existe");
        _repositorio.Empresas.Should().ContainSingle();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Una_Empresa_contraparte_de_otro_Tenant_con_el_mismo_CIF_no_se_reutiliza_y_se_crea_la_del_Tenant_actual()
    {
        var ajena = Sembrar(Empresa.CrearComoContraparte("Excavaciones Ebro S.L.", CifContraparte), tenantId: Guid.NewGuid());

        // Otra razón social a propósito: aquí se fija el CIF; la misma razón social en otro Tenant la cubre la importación.
        var resultado = await Handler().Handle(
            new DarDeAltaEmpresaContratistaCommand(CifContraparte, "Excavaciones Ebro Aragón S.L.", "43.21", "No tiene SPA"), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Reutilizada.Should().BeFalse();
        resultado.Valor.Id.Should().NotBe(ajena.Id, "el Id de una Empresa de otro Tenant no sale nunca de este alta");
        _repositorio.Empresas.Should().HaveCount(2);
        _unitOfWork.VecesGuardado.Should().Be(1);
    }

    // IN-04 (P-2): con una Empresa de otro Tenant con ese CIF (también la Empresa propia de un Tenant TEC, o una dada de baja),
    // el alta responde exactamente lo mismo que con un CIF que no existe en ningún Tenant: ni reutilizada, ni «de baja», ni
    // «es tu Empresa propia», ni razón social repetida. Solo cambia el Id de la Empresa recién creada. Fija la respuesta del
    // handler; el aislamiento entre Tenants lo simula el repositorio falso y lo garantizan EmpresaRepository y la RLS
    // (AltaEmpresaContratistaBajoRuntimeTests), no este test.
    [Theory]
    [InlineData("Contraparte")]
    [InlineData("DadaDeBaja")]
    [InlineData("PropiaDeUnTenantTec")]
    public async Task El_CIF_de_una_Empresa_de_otro_Tenant_da_exactamente_la_misma_respuesta_que_un_CIF_que_no_existe(string ajena)
    {
        var empresa = ajena == "PropiaDeUnTenantTec"
            ? new Empresa("Excavaciones Ebro S.L.", CifContraparte)
            : Empresa.CrearComoContraparte("Excavaciones Ebro S.L.", CifContraparte);
        if (ajena == "DadaDeBaja")
            empresa.MarcarComoEliminado(Guid.NewGuid());
        Sembrar(empresa, tenantId: Guid.NewGuid());
        var sinNingunaEmpresa = new DarDeAltaEmpresaContratistaCommandTests();
        // La misma razón social que la ajena a propósito: tampoco puede chocar con la de otro Tenant.
        var comando = new DarDeAltaEmpresaContratistaCommand(CifContraparte, "Excavaciones Ebro S.L.", "43.21", "No tiene SPA");

        var resultado = await Handler().Handle(comando, CancellationToken.None);
        var control = await sinNingunaEmpresa.Handler().Handle(comando, CancellationToken.None);

        control.EsExitoso.Should().BeTrue();
        resultado.EsExitoso.Should().Be(control.EsExitoso,
            resultado.EsFallido ? $"el alta no puede distinguir el CIF de otro Tenant: respondió {resultado.Error.Codigo}" : "");
        (resultado.Valor with { Id = Guid.Empty }).Should().Be(control.Valor with { Id = Guid.Empty });
        resultado.Valor.Id.Should().NotBe(empresa.Id);
        _unitOfWork.VecesGuardado.Should().Be(sinNingunaEmpresa._unitOfWork.VecesGuardado);
    }

    [Fact]
    public async Task Con_el_CIF_de_una_Empresa_contraparte_dada_de_baja_pide_restaurarla_sin_guardar()
    {
        var baja = Sembrar(Empresa.CrearComoContraparte("Excavaciones Ebro S.L.", CifContraparte));
        baja.MarcarComoEliminado(Guid.NewGuid());

        var resultado = await Handler().Handle(new DarDeAltaEmpresaContratistaCommand(CifContraparte, "Excavaciones Ebro S.L.", "43.21", "No tiene SPA"), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Empresa.CifDeBaja");
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Con_el_CIF_de_la_Empresa_propia_del_Tenant_falla_sin_guardar()
    {
        Sembrar(new Empresa("Valida Propia S.L.", CifPropia));

        var resultado = await Handler().Handle(new DarDeAltaEmpresaContratistaCommand(CifPropia, "Valida Propia S.L.", "43.21", "No tiene SPA"), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("EmpresaContratista.EsEmpresaPropia");
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Con_un_CIF_nuevo_y_la_razon_social_de_otra_Empresa_del_Tenant_falla_sin_guardar()
    {
        Sembrar(Empresa.CrearComoContraparte("Excavaciones Ebro S.L.", CifContraparte));

        var resultado = await Handler().Handle(new DarDeAltaEmpresaContratistaCommand(CifLibre, "excavaciones ebro s.l.", "43.21", "No tiene SPA"), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Empresa.RazonSocialDuplicada");
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Sin_la_capacidad_de_gestionar_Inbound_no_busca_ni_guarda()
    {
        Sembrar(Empresa.CrearComoContraparte("Excavaciones Ebro S.L.", CifContraparte));
        var autorizacion = new AutorizacionQueNiega();

        var resultado = await Handler(autorizacion).Handle(
            new DarDeAltaEmpresaContratistaCommand(CifContraparte, "Excavaciones Ebro S.L.", "43.21", "No tiene SPA"), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(AutorizacionInboundErrores.SinCapacidad.Codigo, "ni siquiera la reutilización revela si el CIF existe");
        autorizacion.Pedidas.Should().Equal(CapacidadInbound.GestionarInbound);
        _repositorio.ConsultasDeDuplicadoUnitarias.Should().Be(0);
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Theory]
    [InlineData("", "Montajes Moncayo S.L.", nameof(DarDeAltaEmpresaContratistaCommand.Cif))]
    [InlineData("B10380187", "Montajes Moncayo S.L.", nameof(DarDeAltaEmpresaContratistaCommand.Cif))]
    [InlineData(CifLibre, "  ", nameof(DarDeAltaEmpresaContratistaCommand.RazonSocial))]
    public void El_validador_exige_un_CIF_o_NIF_valido_y_la_razon_social(string cif, string razonSocial, string campo)
    {
        var resultado = new DarDeAltaEmpresaContratistaCommandValidator().Validate(new DarDeAltaEmpresaContratistaCommand(cif, razonSocial, "43.21", "No tiene SPA"));

        resultado.IsValid.Should().BeFalse();
        resultado.Errors.Select(e => e.PropertyName).Should().Contain(campo);
    }

    [Theory]
    [InlineData(CifLibre)]
    [InlineData("12345678Z")]
    public void El_validador_admite_el_CIF_de_una_empresa_y_el_DNI_de_un_autonomo(string cif) =>
        new DarDeAltaEmpresaContratistaCommandValidator().Validate(new DarDeAltaEmpresaContratistaCommand(cif, "Montajes Moncayo S.L.", "43.21", "No tiene SPA"))
            .IsValid.Should().BeTrue();

    // ── Selector del paso 1 ──────────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task El_selector_lista_las_Empresas_contraparte_sin_baja_por_razon_social_y_deja_fuera_la_propia()
    {
        var contexto = new EmpresasQueryContextFalso();
        var subcontrata = Empresa.CrearComoSubcontrata("Zeta Montajes S.L.", CifContraparte, "Gestionada");
        var contraparte = Empresa.CrearComoContraparte("Alfa Andamios S.L.", CifLibre);
        var baja = Empresa.CrearComoContraparte("Beta Bajas S.L.", "B10380210");
        baja.MarcarComoEliminado(Guid.NewGuid());
        Empresa[] empresas = [subcontrata, new Empresa("Valida Propia S.L.", CifPropia), contraparte, baja];
        foreach (var empresa in empresas)
            FijarTenant(empresa, _tenant);
        contexto.ListaEmpresas.AddRange(empresas);

        var opciones = await Selector(contexto, new AlcanceDatosServiceFalso())
            .Handle(new ObtenerEmpresasContratistasQuery(), CancellationToken.None);

        opciones.Should().Equal(
            new EmpresaContratistaOpcionDto(contraparte.Id, "Alfa Andamios S.L.", CifLibre),
            new EmpresaContratistaOpcionDto(subcontrata.Id, "Zeta Montajes S.L.", CifContraparte));
    }

    [Fact]
    public async Task Sin_la_capacidad_de_gestionar_Inbound_el_selector_sale_vacio()
    {
        var contexto = new EmpresasQueryContextFalso();
        // Del Tenant actual: que la lista vacía solo pueda venir de la capacidad, no del filtro de Tenant del selector.
        var contraparte = Empresa.CrearComoContraparte("Alfa Andamios S.L.", CifLibre);
        FijarTenant(contraparte, _tenant);
        contexto.ListaEmpresas.Add(contraparte);
        var autorizacion = new AutorizacionQueNiega();

        var opciones = await Selector(contexto, new AlcanceDatosServiceFalso(), autorizacion)
            .Handle(new ObtenerEmpresasContratistasQuery(), CancellationToken.None);

        opciones.Should().BeEmpty();
        autorizacion.Pedidas.Should().Equal(CapacidadInbound.GestionarInbound);
    }

    // ── Asignación de Cartera (B-06, opción (a)) ─────────────────────────────────────────────────────────────────────────
    //
    // Tenant con dos Clientes empresariales, A (en la cartera del Gestor CAE) y B (fuera), una Subcontrata de cada uno (SA,
    // visible por A; SB, solo de B), una Empresa P que trabaja para B y que la cartera deja ver solo por la lista de Empresas
    // visibles, y una Empresa contraparte C sin ninguna Relación Empresarial, como las que crea Inbound.

    private const string CifClienteA = "B10380228";
    private const string CifClienteB = "B10380236";
    private const string CifSubcontrataA = "B10380244";
    private const string CifSubcontrataB = "B10380251";
    private const string CifVisiblePorEmpresas = "B10380277";

    private sealed record EscenarioCartera(
        Empresa ClienteA, Empresa ClienteB, Empresa SubcontrataA, Empresa SubcontrataB, Empresa VisiblePorEmpresas, Empresa SinRol)
    {
        public IEnumerable<Empresa> Todas => [ClienteA, ClienteB, SubcontrataA, SubcontrataB, VisiblePorEmpresas, SinRol];

        // Lo que devuelve IAlcanceDatosService a un Gestor CAE con Asignación de Cartera solo sobre A.
        public AlcanceDatosServiceFalso AlcanceSoloA() => new(
            tieneAccesoTotal: false, clienteIdsVisibles: [ClienteA.Id], empresaIdsVisibles: [VisiblePorEmpresas.Id],
            subcontrataIdsVisibles: [SubcontrataA.Id]);

        // Una Asignación de Cartera universal: listas explícitas (que no traen las bajas) y el Tenant entero, sin acceso total.
        public AlcanceDatosServiceFalso AlcanceUniversal() => new CarteraUniversal([ClienteA.Id]);
    }

    private sealed class CarteraUniversal(IReadOnlyList<Guid> clientes)
        : AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: clientes, empresaIdsVisibles: [], subcontrataIdsVisibles: []),
          IAlcanceDatosService
    {
        public Task<bool> AlcanzaElTenantEnteroAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
    }

    private EscenarioCartera SembrarCartera(EmpresasQueryContextFalso contexto)
    {
        var escenario = new EscenarioCartera(
            Empresa.CrearComoCliente("Alfa Cliente S.A.", CifClienteA, esCritico: false, notas: null, ejecutivoUsuarioId: null),
            Empresa.CrearComoCliente("Beta Cliente S.A.", CifClienteB, esCritico: false, notas: null, ejecutivoUsuarioId: null),
            Empresa.CrearComoSubcontrata("Gamma Subcontrata de A S.L.", CifSubcontrataA, "Gestionada"),
            Empresa.CrearComoSubcontrata("Delta Subcontrata de B S.L.", CifSubcontrataB, "Gestionada"),
            Empresa.CrearComoSubcontrata("Eta Proveedora de B S.L.", CifVisiblePorEmpresas, "Gestionada"),
            Empresa.CrearComoContraparte("Epsilon Contratista S.L.", CifContraparte));
        foreach (var empresa in escenario.Todas)
        {
            Sembrar(empresa);
            contexto.ListaEmpresas.Add(empresa);
        }

        var ahora = DateTime.UtcNow;
        contexto.ListaRelacionesEmpresariales.Add(RelacionEmpresarial.Crear(escenario.SubcontrataA.Id, escenario.ClienteA.Id, ahora));
        contexto.ListaRelacionesEmpresariales.Add(RelacionEmpresarial.Crear(escenario.SubcontrataB.Id, escenario.ClienteB.Id, ahora));
        contexto.ListaRelacionesEmpresariales.Add(RelacionEmpresarial.Crear(escenario.VisiblePorEmpresas.Id, escenario.ClienteB.Id, ahora));
        return escenario;
    }

    private Task<IReadOnlyList<EmpresaContratistaOpcionDto>> SelectorAsync(
        EmpresasQueryContextFalso contexto, IAlcanceDatosService alcance, PapelActivo papel = PapelActivo.TenantDeOrigen) =>
        Selector(contexto, alcance, papel: papel).Handle(new ObtenerEmpresasContratistasQuery(), CancellationToken.None);

    [Fact]
    public async Task Con_cartera_solo_sobre_A_el_selector_lista_A_su_Subcontrata_las_Empresas_visibles_y_las_contraparte_sin_rol_y_nada_mas_de_B()
    {
        var e = SembrarCartera(_contexto);

        var opciones = await SelectorAsync(_contexto, e.AlcanceSoloA());

        opciones.Select(o => o.Id).Should().Equal([e.ClienteA.Id, e.SinRol.Id, e.VisiblePorEmpresas.Id, e.SubcontrataA.Id],
            "fuera de la cartera quedan el Cliente empresarial B y su Subcontrata; la Empresa visible por la cartera y la contraparte sin Relación Empresarial se ven");
    }

    [Fact]
    public async Task Con_cartera_universal_el_selector_lista_todas_las_Empresas_contraparte_aunque_las_listas_no_las_traigan()
    {
        var e = SembrarCartera(_contexto);

        var opciones = await SelectorAsync(_contexto, e.AlcanceUniversal());

        opciones.Should().HaveCount(6, "el Tenant entero no se recorta por las listas explícitas de la cartera universal");
    }

    [Fact]
    public async Task Con_cartera_universal_el_CIF_de_una_baja_pide_restaurarla()
    {
        var e = SembrarCartera(_contexto);
        e.SubcontrataB.MarcarComoEliminado(Guid.NewGuid());

        var resultado = await Handler(alcance: e.AlcanceUniversal()).Handle(
            new DarDeAltaEmpresaContratistaCommand(CifSubcontrataB, "Delta Subcontrata de B S.L.", "43.21", "No tiene SPA"), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Empresa.CifDeBaja", "una baja del Tenant entero está en su alcance aunque no esté en las listas");
    }

    // ── Papel Inbound (B-06, opción 2) ───────────────────────────────────────────────────────────────────────────────────
    //
    // Con papel Inbound no se abren los lectores de Outbound del Tenant TCE (B-03): ni los Clientes empresariales ni las
    // Subcontratas de Outbound, aunque su cartera sea la del Tenant entero (CHECK D-7). Solo las contraparte sin Relación
    // Empresarial y las Empresas contratistas de los contratos de acceso que ve.

    private void SembrarContrato(Empresa cliente, Empresa contratista) =>
        _contratos.ListaContratos.Add(ContratoAcceso.Crear(
            cliente.Id, Guid.NewGuid(), contratista.Id, DateOnly.FromDateTime(DateTime.UtcNow), null, null));

    [Fact]
    public async Task Con_papel_Inbound_el_selector_lista_las_Empresas_contratistas_de_sus_contratos_y_las_contraparte_sin_rol()
    {
        var e = SembrarCartera(_contexto);
        SembrarContrato(e.ClienteB, e.SubcontrataB);

        var opciones = await SelectorAsync(_contexto, new AlcanceDatosServiceFalso(), PapelActivo.Inbound);

        opciones.Select(o => o.Id).Should().Equal([e.SubcontrataB.Id, e.SinRol.Id],
            "ni los Clientes empresariales ni las Subcontratas de Outbound que no son Empresa contratista de un contrato de acceso");
    }

    [Fact]
    public async Task Con_papel_Inbound_no_cuenta_un_contrato_de_un_Cliente_empresarial_que_no_ve()
    {
        var e = SembrarCartera(_contexto);
        SembrarContrato(e.ClienteB, e.SubcontrataB);

        var opciones = await SelectorAsync(
            _contexto, new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [e.ClienteA.Id]), PapelActivo.Inbound);

        opciones.Select(o => o.Id).Should().Equal(e.SinRol.Id);
    }

    [Theory]
    [InlineData(CifClienteA)]
    [InlineData(CifSubcontrataA)]
    public async Task Con_papel_Inbound_el_CIF_de_una_Empresa_de_Outbound_no_se_reutiliza_ni_se_nombra(string cif)
    {
        SembrarCartera(_contexto);

        var resultado = await Handler(papel: PapelActivo.Inbound).Handle(
            new DarDeAltaEmpresaContratistaCommand(cif, "Nombre escrito a mano S.L.", "43.21", "No tiene SPA"), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Empresa.CifDuplicado");
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Theory]
    [InlineData(CifSubcontrataB)]
    [InlineData(CifContraparte)]
    public async Task Con_papel_Inbound_se_reutilizan_la_Empresa_contratista_de_un_contrato_y_la_contraparte_sin_rol(string cif)
    {
        var e = SembrarCartera(_contexto);
        SembrarContrato(e.ClienteB, e.SubcontrataB);
        var esperada = e.Todas.Single(x => x.Cif == cif);

        var resultado = await Handler(papel: PapelActivo.Inbound).Handle(
            new DarDeAltaEmpresaContratistaCommand(cif, "Nombre escrito a mano S.L.", "43.21", "No tiene SPA"), CancellationToken.None);

        resultado.Valor.Should().Be(new EmpresaContratistaDadaDeAlta(esperada.Id, esperada.RazonSocial, cif, Reutilizada: true));
    }

    // ── R2-01: el CIF de un Cliente empresarial recién dado de alta, sin ninguna Relación Empresarial ───────────────────────

    private const string CifClienteNuevo = "B10380285";

    /// <summary>Un Cliente empresarial (o, con <paramref name="cliente"/> en false, una Subcontrata) sin ninguna Relación Empresarial.</summary>
    private Empresa SembrarClienteNuevoSinRelaciones(bool dadoDeBaja = false, bool cliente = true)
    {
        var empresa = cliente
            ? Empresa.CrearComoCliente("Kappa Cliente Nuevo S.A.", CifClienteNuevo, esCritico: false, notas: null, ejecutivoUsuarioId: null)
            : Empresa.CrearComoSubcontrata("Kappa Cliente Nuevo S.A.", CifClienteNuevo, "Gestionada");
        if (dadoDeBaja)
            empresa.MarcarComoEliminado(Guid.NewGuid());
        Sembrar(empresa);
        _contexto.ListaEmpresas.Add(empresa);
        return empresa;
    }

    [Theory]
    [InlineData(PapelActivo.TenantDeOrigen, true, false)]
    [InlineData(PapelActivo.Inbound, true, false)]
    [InlineData(PapelActivo.TenantDeOrigen, false, false)]
    [InlineData(PapelActivo.Inbound, false, false)]
    [InlineData(PapelActivo.TenantDeOrigen, true, true)]
    [InlineData(PapelActivo.Inbound, true, true)]
    [InlineData(PapelActivo.TenantDeOrigen, false, true)]
    [InlineData(PapelActivo.Inbound, false, true)]
    public async Task El_CIF_de_un_Cliente_empresarial_o_una_Subcontrata_sin_relaciones_fuera_de_su_alcance_no_se_reutiliza_ni_se_nombra(
        PapelActivo papel, bool cliente, bool dadoDeBaja)
    {
        var e = SembrarCartera(_contexto);
        var empresa = SembrarClienteNuevoSinRelaciones(dadoDeBaja, cliente);
        var alcance = papel == PapelActivo.Inbound ? new AlcanceDatosServiceFalso() : e.AlcanceSoloA();

        var resultado = await Handler(alcance: alcance, papel: papel).Handle(
            new DarDeAltaEmpresaContratistaCommand(CifClienteNuevo, "Nombre escrito a mano S.L.", "43.21", "No tiene SPA"), CancellationToken.None);

        // El mismo error, con el mismo texto, esté activa o de baja: solo que existe una Empresa con ese CIF (riesgo residual).
        resultado.Error.Should().Be(DuplicadosEmpresa.ErrorDuplicado(dadaDeBaja: false),
            "ni su Id ni su razón social ni si está de baja: lo mismo que un CIF repetido de Outbound");
        resultado.Error.Mensaje.Should().Be(DuplicadosEmpresa.ErrorDuplicado(dadaDeBaja: false).Mensaje).And.NotContain(empresa.RazonSocial);
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Theory]
    [InlineData(PapelActivo.TenantDeOrigen, false, "Kappa Cliente Nuevo S.A.")]
    [InlineData(PapelActivo.TenantDeOrigen, true, "Kappa Cliente Nuevo S.A.")]
    [InlineData(PapelActivo.TenantDeOrigen, false, "KAPPA cliente nuevo s.a.")]
    [InlineData(PapelActivo.TenantDeOrigen, true, "KAPPA cliente nuevo s.a.")]
    [InlineData(PapelActivo.Inbound, false, "KAPPA cliente nuevo s.a.")]
    [InlineData(PapelActivo.Inbound, true, "KAPPA cliente nuevo s.a.")]
    public async Task La_razon_social_de_un_Cliente_empresarial_sin_relaciones_fuera_de_su_alcance_responde_igual_este_activo_o_de_baja(
        PapelActivo papel, bool dadoDeBaja, string razonSocialEscrita)
    {
        // R2-01, ronda 2: activas y bajas se comparan con el mismo criterio, sin distinguir mayúsculas. Antes una variante de grafía
        // se rechazaba si la Empresa estaba activa y se creaba si estaba de baja, y eso decía cuál de las dos había.
        var e = SembrarCartera(_contexto);
        SembrarClienteNuevoSinRelaciones(dadoDeBaja);
        var alcance = papel == PapelActivo.Inbound ? new AlcanceDatosServiceFalso() : e.AlcanceSoloA();

        var resultado = await Handler(alcance: alcance, papel: papel).Handle(
            new DarDeAltaEmpresaContratistaCommand("B10380293", razonSocialEscrita, "43.21", "No tiene SPA"), CancellationToken.None);

        resultado.Error.Should().Be(DuplicadosEmpresa.ErrorRazonSocialDuplicada(dadaDeBaja: false));
        resultado.Error.Mensaje.Should().Be(DuplicadosEmpresa.ErrorRazonSocialDuplicada(dadaDeBaja: false).Mensaje);
        _repositorio.Empresas.Should().NotContain(x => x.Cif == "B10380293", "no se crea ninguna Empresa");
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Theory]
    [InlineData(PapelActivo.TenantDeOrigen, false)]
    [InlineData(PapelActivo.TenantDeOrigen, true)]
    [InlineData(PapelActivo.Inbound, false)]
    [InlineData(PapelActivo.Inbound, true)]
    public async Task Con_una_baja_elegible_y_otra_Empresa_fuera_de_su_alcance_activa_o_de_baja_la_razon_social_responde_igual(
        PapelActivo papel, bool otraDeBaja)
    {
        // R2-01, ronda 3: coincidencia mixta. La contraparte sin rol C, de baja, la puede elegir; un Cliente empresarial sin
        // relaciones con la misma razón social en otras mayúsculas queda fuera de su alcance. Antes, si el Cliente empresarial
        // estaba de baja la respuesta pedía restaurar y si estaba activo no: eso decía en qué estado estaba.
        var e = SembrarCartera(_contexto);
        e.SinRol.MarcarComoEliminado(Guid.NewGuid());
        var fuera = Empresa.CrearComoCliente("EPSILON CONTRATISTA S.L.", CifClienteNuevo, esCritico: false, notas: null, ejecutivoUsuarioId: null);
        if (otraDeBaja)
            fuera.MarcarComoEliminado(Guid.NewGuid());
        Sembrar(fuera);
        _contexto.ListaEmpresas.Add(fuera);
        var alcance = papel == PapelActivo.Inbound ? new AlcanceDatosServiceFalso() : e.AlcanceSoloA();

        var resultado = await Handler(alcance: alcance, papel: papel).Handle(
            new DarDeAltaEmpresaContratistaCommand("B10380293", e.SinRol.RazonSocial, "43.21", "No tiene SPA"), CancellationToken.None);

        resultado.Error.Should().Be(DuplicadosEmpresa.ErrorRazonSocialDuplicada(dadaDeBaja: false),
            "con una coincidencia fuera de su alcance no se ofrece restaurar, esté esa otra activa o de baja");
        resultado.Error.Mensaje.Should().Be(DuplicadosEmpresa.ErrorRazonSocialDuplicada(dadaDeBaja: false).Mensaje);
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Control_con_el_Tenant_entero_una_variante_de_mayusculas_de_una_baja_pide_restaurarla()
    {
        SembrarCartera(_contexto);
        SembrarClienteNuevoSinRelaciones(dadoDeBaja: true);

        var resultado = await Handler(alcance: new AlcanceDatosServiceFalso()).Handle(
            new DarDeAltaEmpresaContratistaCommand("B10380293", "KAPPA cliente nuevo s.a.", "43.21", "No tiene SPA"), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Empresa.RazonSocialDeBaja", "la baja se encuentra sin distinguir mayúsculas");
    }

    [Fact]
    public async Task Control_con_el_Tenant_entero_el_CIF_de_un_Cliente_empresarial_sin_relaciones_se_reutiliza()
    {
        SembrarCartera(_contexto);
        var cliente = SembrarClienteNuevoSinRelaciones();

        var resultado = await Handler(alcance: new AlcanceDatosServiceFalso()).Handle(
            new DarDeAltaEmpresaContratistaCommand(CifClienteNuevo, "Nombre escrito a mano S.L.", "43.21", "No tiene SPA"), CancellationToken.None);

        resultado.Valor.Should().Be(new EmpresaContratistaDadaDeAlta(cliente.Id, "Kappa Cliente Nuevo S.A.", CifClienteNuevo, Reutilizada: true));
    }

    [Fact]
    public async Task Control_con_el_Tenant_entero_la_razon_social_de_un_Cliente_empresarial_sin_relaciones_dado_de_baja_pide_restaurarla()
    {
        SembrarCartera(_contexto);
        SembrarClienteNuevoSinRelaciones(dadoDeBaja: true);

        var resultado = await Handler(alcance: new AlcanceDatosServiceFalso()).Handle(
            new DarDeAltaEmpresaContratistaCommand("B10380293", "Kappa Cliente Nuevo S.A.", "43.21", "No tiene SPA"), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Empresa.RazonSocialDeBaja");
    }

    [Fact]
    public async Task Con_cartera_acotada_y_vacia_el_selector_solo_lista_las_contraparte_sin_rol()
    {
        var e = SembrarCartera(_contexto);

        var opciones = await SelectorAsync(_contexto, new AlcanceDatosServiceFalso(tieneAccesoTotal: false));

        opciones.Select(o => o.Id).Should().Equal(e.SinRol.Id);
    }

    [Fact]
    public async Task Con_alcance_del_Tenant_entero_el_selector_lista_todas_las_Empresas_contraparte()
    {
        var e = SembrarCartera(_contexto);

        var opciones = await SelectorAsync(_contexto, new AlcanceDatosServiceFalso());

        opciones.Select(o => o.Id).Should().Equal(
            [e.ClienteA.Id, e.ClienteB.Id, e.SubcontrataB.Id, e.SinRol.Id, e.VisiblePorEmpresas.Id, e.SubcontrataA.Id],
            "por razón social: Alfa, Beta, Delta, Epsilon, Eta, Gamma");
    }

    [Fact]
    public async Task El_selector_desempata_por_Id_dos_razones_sociales_iguales()
    {
        var primera = Empresa.CrearComoContraparte("Igual S.L.", CifLibre);
        var segunda = Empresa.CrearComoContraparte("Igual S.L.", "B10380269");
        var (menor, mayor) = primera.Id.CompareTo(segunda.Id) < 0 ? (primera, segunda) : (segunda, primera);
        FijarTenant(primera, _tenant);
        FijarTenant(segunda, _tenant);
        _contexto.ListaEmpresas.AddRange([mayor, menor]);

        var opciones = await SelectorAsync(_contexto, new AlcanceDatosServiceFalso());

        opciones.Select(o => o.Id).Should().Equal(menor.Id, mayor.Id);
    }

    [Theory]
    [InlineData(CifClienteB)]
    [InlineData(CifSubcontrataB)]
    public async Task Con_cartera_solo_sobre_A_el_CIF_de_una_Empresa_fuera_de_cartera_no_se_reutiliza_ni_se_nombra(string cif)
    {
        var e = SembrarCartera(_contexto);

        var resultado = await Handler(alcance: e.AlcanceSoloA()).Handle(
            new DarDeAltaEmpresaContratistaCommand(cif, "Nombre escrito a mano S.L.", "43.21", "No tiene SPA"), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Empresa.CifDuplicado", "lo mismo que responde el alta de Empresa de Outbound ante un CIF repetido");
        resultado.Error.Mensaje.Should().NotContain(e.ClienteB.RazonSocial).And.NotContain(e.SubcontrataB.RazonSocial);
        _repositorio.Empresas.Should().HaveCount(6, "no se crea otra Empresa con el mismo CIF");
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Con_cartera_solo_sobre_A_una_Empresa_fuera_de_cartera_dada_de_baja_no_revela_que_esta_de_baja()
    {
        var e = SembrarCartera(_contexto);
        e.ClienteB.MarcarComoEliminado(Guid.NewGuid());

        var resultado = await Handler(alcance: e.AlcanceSoloA()).Handle(
            new DarDeAltaEmpresaContratistaCommand(CifClienteB, "Beta Cliente S.A.", "43.21", "No tiene SPA"), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Empresa.CifDuplicado");
    }

    [Theory]
    [InlineData(CifClienteA)]
    [InlineData(CifSubcontrataA)]
    [InlineData(CifContraparte)]
    [InlineData(CifVisiblePorEmpresas)]
    public async Task Con_cartera_solo_sobre_A_se_reutilizan_A_su_Subcontrata_las_Empresas_visibles_y_la_contraparte_sin_rol(string cif)
    {
        var e = SembrarCartera(_contexto);
        var esperada = e.Todas.Single(x => x.Cif == cif);

        var resultado = await Handler(alcance: e.AlcanceSoloA()).Handle(
            new DarDeAltaEmpresaContratistaCommand(cif, "Nombre escrito a mano S.L.", "43.21", "No tiene SPA"), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Should().Be(new EmpresaContratistaDadaDeAlta(esperada.Id, esperada.RazonSocial, cif, Reutilizada: true));
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Con_alcance_del_Tenant_entero_se_reutiliza_una_Empresa_de_cualquier_Cliente_empresarial()
    {
        var e = SembrarCartera(_contexto);

        var resultado = await Handler().Handle(new DarDeAltaEmpresaContratistaCommand(CifSubcontrataB, "Otro", "43.21", "No tiene SPA"), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Id.Should().Be(e.SubcontrataB.Id);
        resultado.Valor.Reutilizada.Should().BeTrue();
    }

    // ── Dos altas a la vez con el mismo CIF ──────────────────────────────────────────────────────────────────────────────

    /// <summary>Simula la otra alta que gana la carrera: al guardar, su Empresa ya está y el índice único de CIF rechaza la nuestra.</summary>
    private sealed class GuardadoQuePierdeLaCarrera(Action alGuardar, bool porRazonSocial = false) : IUnitOfWork
    {
        public int Intentos { get; private set; }

        public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            Intentos++;
            alGuardar();
            throw porRazonSocial
                ? new DatoEmpresaDuplicadoException(["Montajes Moncayo S.L."], true, new InvalidOperationException("IX_Empresas_TenantId_RazonSocial"))
                : new CifEmpresaDuplicadoException([CifLibre], new InvalidOperationException("IX_Empresas_TenantId_Cif"));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Si_otra_alta_guarda_antes_el_mismo_CIF_se_relee_y_se_reutiliza_la_que_gano(bool chocaPorRazonSocial)
    {
        Empresa? ganadora = null;
        var guardado = new GuardadoQuePierdeLaCarrera(() =>
            ganadora = Sembrar(Empresa.CrearComoContraparte("Montajes Moncayo Ganadora S.L.", CifLibre)), chocaPorRazonSocial);

        var resultado = await Handler(unitOfWork: guardado).Handle(
            new DarDeAltaEmpresaContratistaCommand(CifLibre, "Montajes Moncayo S.L.", "43.21", "No tiene SPA"), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue("la segunda alta no es un error: el CIF ya está y se elige esa Empresa");
        resultado.Valor.Should().Be(new EmpresaContratistaDadaDeAlta(ganadora!.Id, "Montajes Moncayo Ganadora S.L.", CifLibre, Reutilizada: true));
        guardado.Intentos.Should().Be(1, "no se reintenta el guardado");
    }

    [Fact]
    public async Task Si_el_choque_de_CIF_no_deja_ninguna_Empresa_que_releer_el_error_sigue_su_curso()
    {
        var guardado = new GuardadoQuePierdeLaCarrera(() => { });

        var alta = () => Handler(unitOfWork: guardado).Handle(
            new DarDeAltaEmpresaContratistaCommand(CifLibre, "Montajes Moncayo S.L.", "43.21", "No tiene SPA"), CancellationToken.None);

        await alta.Should().ThrowAsync<CifEmpresaDuplicadoException>("DuplicadosEmpresaBehavior lo traduce al error de CIF repetido");
    }

    [Fact]
    public async Task Si_otra_alta_guarda_antes_la_misma_razon_social_con_otro_CIF_responde_el_error_de_razon_social()
    {
        var guardado = new GuardadoQuePierdeLaCarrera(
            () => Sembrar(Empresa.CrearComoContraparte("Montajes Moncayo S.L.", "B10380285")), porRazonSocial: true);

        var resultado = await Handler(unitOfWork: guardado).Handle(
            new DarDeAltaEmpresaContratistaCommand(CifLibre, "Montajes Moncayo S.L.", "43.21", "No tiene SPA"), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Empresa.RazonSocialDuplicada", "el formulario lo enseña junto a la razón social");
    }

    // ── Razón social con la misma regla de visibilidad que el CIF ────────────────────────────────────────────────────────

    [Fact]
    public async Task Con_cartera_solo_sobre_A_la_razon_social_de_una_baja_fuera_de_cartera_no_revela_que_esta_de_baja()
    {
        var e = SembrarCartera(_contexto);
        e.SubcontrataB.MarcarComoEliminado(Guid.NewGuid());

        var resultado = await Handler(alcance: e.AlcanceSoloA()).Handle(
            new DarDeAltaEmpresaContratistaCommand(CifLibre, e.SubcontrataB.RazonSocial, "43.21", "No tiene SPA"), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Empresa.RazonSocialDuplicada");
    }

    [Fact]
    public async Task Con_cartera_solo_sobre_A_la_razon_social_de_una_contraparte_sin_rol_de_baja_pide_restaurarla()
    {
        var e = SembrarCartera(_contexto);
        e.SinRol.MarcarComoEliminado(Guid.NewGuid());

        var resultado = await Handler(alcance: e.AlcanceSoloA()).Handle(
            new DarDeAltaEmpresaContratistaCommand(CifLibre, e.SinRol.RazonSocial, "43.21", "No tiene SPA"), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Empresa.RazonSocialDeBaja");
    }

    [Fact]
    public async Task La_razon_social_se_guarda_recortada()
    {
        var resultado = await Handler().Handle(new DarDeAltaEmpresaContratistaCommand(CifLibre, "  Montajes Moncayo S.L.  ", "43.21", "No tiene SPA"), CancellationToken.None);

        resultado.Valor.RazonSocial.Should().Be("Montajes Moncayo S.L.");
        _repositorio.Empresas.Single().RazonSocial.Should().Be("Montajes Moncayo S.L.");
    }

    private sealed class AutorizacionQueNiega : IAutorizacionInbound
    {
        public List<CapacidadInbound> Pedidas { get; } = [];

        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken)
        {
            Pedidas.Add(capacidad);
            return Task.FromResult(false);
        }
    }
}
