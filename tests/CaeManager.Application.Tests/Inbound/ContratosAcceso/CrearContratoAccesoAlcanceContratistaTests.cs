using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.CrearContratoAcceso;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Configuracion;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.RelacionesEmpresariales;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

/// <summary>
/// El alta de un contrato de acceso mantiene la autorización de escritura aunque el selector muestre más Empresas por A-2
/// (AlcanceEmpresasContratistas, B-06): con Asignación de Cartera, su cartera más las contraparte libres (sin rol de Outbound en
/// la fila ni Relación Empresarial); con papel Inbound, las contraparte libres y las Empresas contratistas de sus contratos de
/// acceso, nunca un Cliente empresarial ni una Subcontrata de Outbound, tampoco sin relaciones (R2-01). Fuera de ese universo responde el mismo «no encontrado» que un Centro inexistente, sin el Id ni
/// la razón social de la Empresa. El aislamiento de verdad entre Tenants (filtro de EF y RLS) no se prueba aquí: el doble de
/// Empresas no filtra por Tenant, y por eso el caso de otro Tenant prueba que la comprobación de Application falla sola.
/// <para>
/// Tenant con dos Clientes empresariales, A (en la cartera del Gestor CAE) y B (fuera), una Subcontrata de cada uno (SA, visible
/// por A; SB, solo de B), una Empresa contraparte C sin ninguna Relación Empresarial y la Empresa propia del Tenant. El
/// contrato se da de alta en un Centro de A.
/// </para>
/// </summary>
public class CrearContratoAccesoAlcanceContratistaTests
{
    private static readonly DateOnly Inicio = new(2026, 3, 1);
    private const string CodigoNoEncontrado = "ContratoAcceso.CentroNoEncontrado";

    private readonly Guid _tenant = Guid.NewGuid();
    private readonly ContratoAccesoRepositorioFalso _repositorio = new();
    private readonly CentrosQueryContextFalso _centros = new();
    private readonly EmpresasQueryContextFalso _empresas = new();
    private readonly ContratosAccesoQueryContextFalso _contratos = new();
    private readonly UnitOfWorkFalso _unitOfWork = new();

    private readonly Empresa _clienteA = Empresa.CrearComoCliente("Alfa Cliente S.A.", "B10380228", esCritico: false, notas: null, ejecutivoUsuarioId: null);
    private readonly Empresa _clienteB = Empresa.CrearComoCliente("Beta Cliente S.A.", "B10380236", esCritico: false, notas: null, ejecutivoUsuarioId: null);
    private readonly Empresa _subcontrataA = Empresa.CrearComoSubcontrata("Gamma Subcontrata de A S.L.", "B10380244", "Gestionada");
    private readonly Empresa _subcontrataB = Empresa.CrearComoSubcontrata("Delta Subcontrata de B S.L.", "B10380251", "Gestionada");
    private readonly Empresa _sinRol = Empresa.CrearComoContraparte("Epsilon Contratista S.L.", "B10380194");
    private readonly Empresa _propia = new("Valida Propia S.L.", "B10380202");
    private readonly Centro _centroDeA;

    public CrearContratoAccesoAlcanceContratistaTests()
    {
        foreach (var empresa in new[] { _clienteA, _clienteB, _subcontrataA, _subcontrataB, _sinRol, _propia })
            _empresas.ListaEmpresas.Add(TenantDeEntidad.Fijar(empresa, _tenant));

        var ahora = RelojDePrueba.Fijo.GetUtcNow().UtcDateTime;
        _empresas.ListaRelacionesEmpresariales.Add(RelacionEmpresarial.Crear(_subcontrataA.Id, _clienteA.Id, ahora));
        _empresas.ListaRelacionesEmpresariales.Add(RelacionEmpresarial.Crear(_subcontrataB.Id, _clienteB.Id, ahora));

        _centroDeA = new Centro(_clienteA.Id, _clienteA.Id, "Centro de trabajo de A");
        _centros.ListaCentros.Add(_centroDeA);
    }

    /// <summary>Lo que devuelve IAlcanceDatosService a un Gestor CAE con Asignación de Cartera solo sobre A.</summary>
    private AlcanceDatosServiceFalso CarteraSoloA() =>
        new(tieneAccesoTotal: false, clienteIdsVisibles: [_clienteA.Id], empresaIdsVisibles: [], centroIdsVisibles: [_centroDeA.Id],
            subcontrataIdsVisibles: [_subcontrataA.Id]);

    /// <summary>Quien da el alta, con el papel con el que opera el Tenant activo (B-02b).</summary>
    private sealed class Usuario(PapelActivo papel) : ICurrentUserService
    {
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>("GestorCae");
        public Task<string?> ObtenerRolOrigenAsync() => Task.FromResult<string?>("GestorCae");
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
        public Task<PapelActivo> ObtenerPapelActivoAsync() => Task.FromResult(papel);
    }

    private Task<Result<Guid>> CrearAsync(
        Empresa contratista, IAlcanceDatosService alcance, PapelActivo papel = PapelActivo.TenantDeOrigen, Guid? tenantSesion = null,
        bool sinTenant = false, string? nombre = "Segundo contrato",
        Func<CrearContratoAccesoCommand, CrearContratoAccesoCommand>? ajustar = null) =>
        new CrearContratoAccesoCommandHandler(
                _repositorio, _centros, _empresas, _contratos, alcance, new Usuario(papel),
                new TenantActualFijo(sinTenant ? null : tenantSesion ?? _tenant), _unitOfWork, new AutorizacionInboundQuePermite(),
                new TransaccionDeComandoFalsa(), new Requisitos.CatalogoBaseQueryContextFalso(),
                new RetirarConFechaCommandsTests.ActividadesFalsas(), RelojDePrueba.Fijo,
                new SinRiesgosDeOrigen(), new ActorAuditoriaFijoFalso(), new Common.AlcanceMemoizadoFalso(alcance), requisitos: null!)
            .Handle((ajustar ?? (c => c))(new CrearContratoAccesoCommand(_clienteA.Id, _centroDeA.Id, contratista.Id, Inicio, null, null,
                ContactoNombre: "Javier Lacasa Pérez", ContactoCorreo: "administracion@contratista.example")
            { Nombre = nombre }), CancellationToken.None);

    private void DebeRechazarseSinNombrarla(Result<Guid> resultado, Empresa contratista)
    {
        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(CodigoNoEncontrado, "el mismo error que un Centro o una Empresa que no existen");
        resultado.Error.Mensaje.Should().NotContain(contratista.Id.ToString()).And.NotContain(contratista.Id.ToString("N"))
            .And.NotContain(contratista.RazonSocial).And.NotContain(contratista.Cif!);
        resultado.Error.Codigo.Should().NotContain(contratista.Id.ToString());
        _repositorio.Contratos.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    private void DebeGuardarse(Result<Guid> resultado, Empresa contratista)
    {
        resultado.EsExitoso.Should().BeTrue();
        _repositorio.Contratos.Should().ContainSingle().Which.EmpresaContratistaId.Should().Be(contratista.Id);
        _unitOfWork.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public void La_clave_pertenece_al_alta_y_se_conserva_al_copiar_el_comando()
    {
        CrearContratoAccesoCommand Nueva() => new(_clienteA.Id, _centroDeA.Id, Guid.NewGuid(), Inicio, null, null);
        var alta = Nueva();
        alta.OperacionAltaId.Should().NotBeEmpty();
        (alta with { }).OperacionAltaId.Should().Be(alta.OperacionAltaId);
        Nueva().OperacionAltaId.Should().NotBe(alta.OperacionAltaId);
        new CrearContratoAccesoCommandValidator().Validate(alta with { OperacionAltaId = Guid.Empty })
            .Errors.Should().Contain(e => e.PropertyName == nameof(CrearContratoAccesoCommand.OperacionAltaId));
    }

    [Fact]
    public async Task Repetir_la_clave_exige_el_mismo_Tenant_propietario_y_cartera_vigente()
    {
        var clave = Guid.NewGuid();
        CrearContratoAccesoCommand Misma(CrearContratoAccesoCommand c) => c with { OperacionAltaId = clave };

        // El doble devuelve también filas de otro Tenant propietario para probar el predicado explícito.
        var ajeno = ContratoAcceso.Crear(_clienteA.Id, _centroDeA.Id, _sinRol.Id, Inicio, null, null);
        ajeno.IdentificarAlta(clave, 0, new string('A', 64));
        _contratos.ListaContratos.Add(TenantDeEntidad.Fijar(ajeno, Guid.NewGuid()));

        var creada = await CrearAsync(_sinRol, CarteraSoloA(), PapelActivo.Inbound, ajustar: Misma);
        creada.EsExitoso.Should().BeTrue();
        var propio = TenantDeEntidad.Fijar(_repositorio.Contratos.Single(), _tenant);
        _contratos.ListaContratos.Add(propio);
        (await CrearAsync(_sinRol, CarteraSoloA(), PapelActivo.Inbound, ajustar: Misma)).Valor.Should().Be(propio.Id);

        var retirada = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [_clienteA.Id], centroIdsVisibles: []);
        (await CrearAsync(_sinRol, retirada, PapelActivo.Inbound, ajustar: Misma)).Error.Codigo.Should().Be(CodigoNoEncontrado);
        _unitOfWork.VecesGuardado.Should().Be(1);
    }

    // ── Nombre del contrato y contrato general del Centro ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Un_segundo_contrato_en_vigor_en_el_mismo_Centro_exige_nombre_y_el_primero_no()
    {
        DebeGuardarse(await CrearAsync(_sinRol, new AlcanceDatosServiceFalso(), PapelActivo.Inbound, nombre: null), _sinRol);

        var primero = TenantDeEntidad.Fijar(ContratoAcceso.Crear(_clienteA.Id, _centroDeA.Id, _sinRol.Id, Inicio, null, null), _tenant);
        _contratos.ListaContratos.Add(primero);
        (await CrearAsync(_sinRol, new AlcanceDatosServiceFalso(), PapelActivo.Inbound, nombre: "  "))
            .Error.Should().Be(ContratoAccesoErrores.NombreObligatorio);

        primero.Finalizar(Inicio.AddDays(1));
        (await CrearAsync(_sinRol, new AlcanceDatosServiceFalso(), PapelActivo.Inbound, nombre: null)).EsExitoso.Should().BeTrue();
    }

    [Fact]
    public async Task Asignar_al_contrato_general_toma_sus_terminos_y_no_repite_Empresa_contratista()
    {
        var condiciones = new CondicionesContratoAccesoDatos(CupoTrabajadores: 12, MotivoCupo: "Aforo").ADominio().Valor;
        var general = TenantDeEntidad.Fijar(ContratoAcceso.Crear(_clienteA.Id, _centroDeA.Id, _subcontrataA.Id, Inicio,
            new DateOnly(2099, 12, 31), null, condiciones, nombre: "Mantenimiento de la planta", general: true), _tenant);
        _repositorio.Contratos.Add(general);
        CrearContratoAccesoCommand AlGeneral(CrearContratoAccesoCommand c) =>
            c with { AsignarAContratoGeneralId = general.ContratoGeneralId, FechaInicio = Inicio.AddYears(1), Nombre = "Otro" };

        (await CrearAsync(_sinRol, new AlcanceDatosServiceFalso(), PapelActivo.Inbound, ajustar: AlGeneral)).EsExitoso.Should().BeTrue();

        var asignada = _repositorio.Contratos.Single(c => c.EmpresaContratistaId == _sinRol.Id);
        asignada.ContratoGeneralId.Should().Be(general.ContratoGeneralId);
        asignada.Nombre.Should().Be("Mantenimiento de la planta");
        (asignada.FechaInicio, asignada.FechaFin, asignada.CupoTrabajadores).Should().Be((general.FechaInicio, general.FechaFin, 12));

        (await CrearAsync(_sinRol, new AlcanceDatosServiceFalso(), PapelActivo.Inbound, ajustar: AlGeneral))
            .Error.Should().Be(ContratoAccesoErrores.EmpresaYaEnGeneral);
    }

    [Theory]
    [InlineData("otro Tenant")]
    [InlineData("otro Centro")]
    [InlineData("cerrado")]
    [InlineData("inexistente")]
    public async Task Un_contrato_general_ajeno_cerrado_o_inexistente_responde_lo_mismo(string caso)
    {
        var general = TenantDeEntidad.Fijar(ContratoAcceso.Crear(_clienteA.Id, caso == "otro Centro" ? Guid.NewGuid() : _centroDeA.Id,
            _subcontrataA.Id, Inicio, null, null, general: true), caso == "otro Tenant" ? Guid.NewGuid() : _tenant);
        if (caso == "cerrado")
            general.Finalizar(Inicio.AddDays(1));
        if (caso != "inexistente")
            _repositorio.Contratos.Add(general);

        var resultado = await CrearAsync(_sinRol, new AlcanceDatosServiceFalso(), PapelActivo.Inbound,
            ajustar: c => c with { AsignarAContratoGeneralId = general.ContratoGeneralId });

        resultado.Error.Should().Be(ContratoAccesoErrores.GeneralNoEncontrado);
        _repositorio.Contratos.Should().NotContain(c => c.EmpresaContratistaId == _sinRol.Id);
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    private Empresa Por(string nombre) => nombre switch
    {
        nameof(_clienteB) => _clienteB,
        nameof(_subcontrataA) => _subcontrataA,
        nameof(_subcontrataB) => _subcontrataB,
        nameof(_sinRol) => _sinRol,
        nameof(_propia) => _propia,
        _ => throw new ArgumentOutOfRangeException(nameof(nombre), nombre, null),
    };

    // ── 1 y 2. Gestor CAE con Asignación de Cartera solo sobre A ─────────────────────────────────────────────────────────

    [Theory]
    [InlineData(nameof(_subcontrataA))]
    [InlineData(nameof(_sinRol))]
    public async Task Con_cartera_solo_sobre_A_crea_el_contrato_con_una_Empresa_de_su_cartera_o_una_contraparte_sin_rol(string nombre)
    {
        var contratista = Por(nombre);

        DebeGuardarse(await CrearAsync(contratista, CarteraSoloA()), contratista);
    }

    [Theory]
    [InlineData(nameof(_clienteB))]
    [InlineData(nameof(_subcontrataB))]
    public async Task Con_cartera_solo_sobre_A_una_Empresa_fuera_de_su_cartera_se_rechaza_sin_nombrarla(string nombre)
    {
        var contratista = Por(nombre);

        DebeRechazarseSinNombrarla(await CrearAsync(contratista, CarteraSoloA()), contratista);
    }

    [Fact]
    public async Task En_origen_ver_una_Empresa_por_un_contrato_visible_en_el_selector_no_autoriza_el_alta_con_ella()
    {
        _contratos.ListaContratos.Add(TenantDeEntidad.Fijar(
            ContratoAcceso.Crear(_clienteA.Id, _centroDeA.Id, _subcontrataB.Id, Inicio.AddYears(-1), null, null), _tenant));

        DebeRechazarseSinNombrarla(await CrearAsync(_subcontrataB, CarteraSoloA()), _subcontrataB);
    }

    // ── 3. Papel Inbound ─────────────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Con_papel_Inbound_crea_el_contrato_con_una_contraparte_sin_rol()
    {
        DebeGuardarse(await CrearAsync(_sinRol, new AlcanceDatosServiceFalso(), PapelActivo.Inbound), _sinRol);
    }

    [Theory]
    [InlineData(nameof(_clienteB))]
    [InlineData(nameof(_subcontrataA))]
    [InlineData(nameof(_subcontrataB))]
    public async Task Con_papel_Inbound_un_Cliente_empresarial_o_una_Subcontrata_de_Outbound_se_rechaza_sin_nombrarla(string nombre)
    {
        // Aunque su cartera sea la del Tenant entero (CHECK D-7): el papel Inbound no abre los lectores de Outbound (B-03).
        var contratista = Por(nombre);

        DebeRechazarseSinNombrarla(await CrearAsync(contratista, new AlcanceDatosServiceFalso(), PapelActivo.Inbound), contratista);
    }

    [Fact]
    public async Task Con_papel_Inbound_una_Subcontrata_que_ya_es_Empresa_contratista_de_un_contrato_suyo_se_acepta()
    {
        _contratos.ListaContratos.Add(ContratoAcceso.Crear(_clienteA.Id, _centroDeA.Id, _subcontrataB.Id, Inicio.AddYears(-1), null, null));

        DebeGuardarse(await CrearAsync(_subcontrataB, new AlcanceDatosServiceFalso(), PapelActivo.Inbound), _subcontrataB);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Con_papel_Inbound_y_cartera_solo_sobre_A_cuenta_la_contratista_de_un_contrato_de_A_y_no_la_de_uno_de_B(bool contratoDeA)
    {
        // La misma Empresa, SB (Subcontrata de B, así que no entra como contraparte sin rol), es Empresa contratista de un
        // contrato de A (en su alcance) o de uno de B (fuera): solo el Cliente empresarial del contrato decide. Sin el contrato
        // de A, el caso positivo fallaría; si contara el de B, el negativo.
        var clienteDelContrato = contratoDeA ? _clienteA : _clienteB;
        _contratos.ListaContratos.Add(ContratoAcceso.Crear(
            clienteDelContrato.Id, Guid.NewGuid(), _subcontrataB.Id, Inicio.AddYears(-1), null, null));

        var resultado = await CrearAsync(_subcontrataB, CarteraSoloA(), PapelActivo.Inbound);

        if (contratoDeA)
            DebeGuardarse(resultado, _subcontrataB);
        else
            DebeRechazarseSinNombrarla(resultado, _subcontrataB);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Con_papel_Inbound_un_contrato_de_acceso_eliminado_no_habilita_a_su_contratista(bool eliminado)
    {
        // Lo excluye el filtro global de soft delete de ContratoAcceso (CaeManagerDbContext.AplicarFiltroTenantConSoftDelete), que
        // el doble reproduce; AlcanceEmpresasContratistas no ignora ese filtro.
        var contrato = ContratoAcceso.Crear(_clienteA.Id, _centroDeA.Id, _subcontrataB.Id, Inicio.AddYears(-1), null, null);
        if (eliminado)
            contrato.MarcarComoEliminado(Guid.NewGuid());
        _contratos.ListaContratos.Add(contrato);

        var resultado = await CrearAsync(_subcontrataB, new AlcanceDatosServiceFalso(), PapelActivo.Inbound);

        if (eliminado)
            DebeRechazarseSinNombrarla(resultado, _subcontrataB);
        else
            DebeGuardarse(resultado, _subcontrataB);
    }

    // ── Otro papel con una cartera acotada cuyas listas vienen null ─────────────────────────────────────────────────────

    [Theory]
    [InlineData(nameof(_sinRol), true)]
    [InlineData(nameof(_subcontrataA), false)]
    [InlineData(nameof(_subcontrataB), false)]
    [InlineData(nameof(_clienteB), false)]
    public async Task Con_cartera_acotada_y_listas_null_sin_el_Tenant_entero_solo_se_acepta_una_contraparte_sin_rol(string nombre, bool aceptada)
    {
        // Falla cerrado: una lista null sin el Tenant entero cuenta como vacía, no como «sin recorte».
        var contratista = Por(nombre);

        var resultado = await CrearAsync(contratista, new CarteraAcotadaConListasNull());

        if (aceptada)
            DebeGuardarse(resultado, contratista);
        else
            DebeRechazarseSinNombrarla(resultado, contratista);
    }

    // ── La Empresa contratista igual al Cliente empresarial, aunque sea elegible ─────────────────────────────────────────

    [Fact]
    public async Task La_contratista_igual_al_Cliente_empresarial_responde_no_encontrado_aunque_el_alcance_la_deje_elegir()
    {
        // A es elegible con el Tenant entero (sin recorte) y con la cartera sobre A (Cliente empresarial visible): sin la guarda
        // del handler, ContratoAcceso.Crear lanzaría en lugar de responder el error uniforme. El validador también lo rechaza.
        foreach (var alcance in new[] { new AlcanceDatosServiceFalso(), CarteraSoloA() })
            DebeRechazarseSinNombrarla(await CrearAsync(_clienteA, alcance), _clienteA);
    }

    // ── 4. Otro Tenant ───────────────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Una_contraparte_sin_rol_de_otro_Tenant_se_rechaza_en_Application_aunque_el_doble_no_filtre_por_Tenant()
    {
        var ajena = TenantDeEntidad.Fijar(Empresa.CrearComoContraparte("Ajena Contratista S.L.", "B10380269"), Guid.NewGuid());
        _empresas.ListaEmpresas.Add(ajena);

        DebeRechazarseSinNombrarla(await CrearAsync(ajena, new AlcanceDatosServiceFalso()), ajena);
    }

    [Fact]
    public async Task Sin_Tenant_resuelto_falla_cerrado()
    {
        DebeRechazarseSinNombrarla(await CrearAsync(_sinRol, new AlcanceDatosServiceFalso(), sinTenant: true), _sinRol);
    }

    // ── El resto del universo del selector ───────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Con_el_Tenant_entero_se_acepta_una_Subcontrata_de_cualquier_Cliente_empresarial()
    {
        DebeGuardarse(await CrearAsync(_subcontrataB, new AlcanceDatosServiceFalso()), _subcontrataB);
    }

    [Fact]
    public async Task La_Empresa_propia_del_Tenant_se_rechaza_aunque_se_alcance_el_Tenant_entero()
    {
        // El selector no la ofrece y el alta mínima de Empresa contratista tampoco la reutiliza (EsEmpresaPropia).
        DebeRechazarseSinNombrarla(await CrearAsync(_propia, new AlcanceDatosServiceFalso()), _propia);
    }

    // ── R2-01: un Cliente empresarial o una Subcontrata sin ninguna Relación Empresarial no es contraparte libre ───────────

    private Empresa SembrarSinRelaciones(bool cliente)
    {
        var empresa = cliente
            ? Empresa.CrearComoCliente("Kappa Cliente Nuevo S.A.", "B10380285", esCritico: false, notas: null, ejecutivoUsuarioId: null)
            : Empresa.CrearComoSubcontrata("Lambda Subcontrata Suelta S.L.", "B10380293", "Gestionada");
        _empresas.ListaEmpresas.Add(TenantDeEntidad.Fijar(empresa, _tenant));
        return empresa;
    }

    [Theory]
    [InlineData(true, PapelActivo.TenantDeOrigen)]
    [InlineData(false, PapelActivo.TenantDeOrigen)]
    [InlineData(true, PapelActivo.Inbound)]
    [InlineData(false, PapelActivo.Inbound)]
    public async Task Un_Cliente_empresarial_o_una_Subcontrata_sin_relaciones_fuera_de_su_alcance_se_rechaza_sin_nombrarla(
        bool cliente, PapelActivo papel)
    {
        var contratista = SembrarSinRelaciones(cliente);
        IAlcanceDatosService alcance = papel == PapelActivo.Inbound ? new AlcanceDatosServiceFalso() : CarteraSoloA();

        DebeRechazarseSinNombrarla(await CrearAsync(contratista, alcance, papel), contratista);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Control_con_el_Tenant_entero_un_Cliente_empresarial_o_una_Subcontrata_sin_relaciones_se_acepta(bool cliente)
    {
        var contratista = SembrarSinRelaciones(cliente);

        DebeGuardarse(await CrearAsync(contratista, new AlcanceDatosServiceFalso()), contratista);
    }
}
