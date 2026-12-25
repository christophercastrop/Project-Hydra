using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.VincularTenantContratista;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratosReferenciaVinculo;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Common;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

/// <summary>
/// El vínculo del contrato de acceso con el Tenant TEC (DN-1, decisión de Chris del 2026-12-05): por el CIF de su Empresa
/// contratista, resuelto en la base (<see cref="IVinculoContratoPorCif"/>, aquí un doble que anota si se le llamó), o copiado
/// de otro contrato del mismo Tenant TCE (atajo). Misma autoridad en los dos: capacidad, lado de gestión y cartera del
/// Cliente empresarial, con el mismo error fuera de cartera que para un contrato que no existe. Qué hace la función bajo
/// <c>cae_app_runtime</c> lo mide la integración (<c>VinculoContratoPorCifBajoRuntimeTests</c>), solo en CI.
/// </summary>
public class VincularTenantContratistaCommandTests
{
    private readonly Guid _clienteEmpresarial = Guid.NewGuid();
    private readonly Guid _empresaContratista = Guid.NewGuid();
    private const string CifConfirmado = "B10380194";
    private readonly ContratoAccesoRepositorioFalso _repositorio = new();
    private readonly ContratosAccesoQueryContextFalso _contexto = new();
    private readonly UnitOfWorkFalso _unitOfWork = new();
    private readonly ContratoAcceso _contrato;

    public VincularTenantContratistaCommandTests()
    {
        _contrato = Contrato(_empresaContratista);
    }

    private ContratoAcceso Contrato(Guid empresaContratista, Guid? tenantTec = null, DateOnly? inicio = null)
    {
        var contrato = ContratoAcceso.Crear(_clienteEmpresarial, Guid.NewGuid(), empresaContratista, inicio ?? new DateOnly(2026, 3, 1), null, null);
        if (tenantTec is { } tenant)
            contrato.VincularTenantContratista(tenant);
        _repositorio.Agregar(contrato);
        _contexto.ListaContratos.Add(contrato);
        return contrato;
    }

    private static AlcanceDatosServiceFalso FueraDeCartera() => new(tieneAccesoTotal: false, clienteIdsVisibles: []);

    private static AlcanceDatosServiceFalso Portal() => new(tieneAccesoTotal: false, clienteIdsVisibles: null, ladoDeGestion: false);

    private VincularTenantContratistaCommandHandler PorCif(
        VinculoFalso vinculo, IAlcanceDatosService? alcance = null, IAutorizacionInbound? autorizacion = null) =>
        new(_repositorio, alcance ?? new AlcanceDatosServiceFalso(), autorizacion ?? new AutorizacionInboundQuePermite(), vinculo,
            alcance as IInvalidadorAlcance ?? new InvalidadorAlcanceInerte());

    private readonly ElegibilidadFalsa _elegibilidad = new(elegible: true);

    private readonly BloqueoEmpresaFalso _bloqueo = new();

    private VincularComoEnContratoCommandHandler Atajo(
        IAlcanceDatosService? alcance = null, IAutorizacionInbound? autorizacion = null, ITenantTecDeReferenciaElegible? elegibilidad = null) =>
        new(_repositorio, _contexto, alcance ?? new AlcanceDatosServiceFalso(), _unitOfWork, autorizacion ?? new AutorizacionInboundQuePermite(),
            elegibilidad ?? _elegibilidad, _bloqueo, alcance as IInvalidadorAlcance ?? new InvalidadorAlcanceInerte());

    [Theory]
    [InlineData(ResultadoVinculoPorCif.Vinculado, null)]
    [InlineData(ResultadoVinculoPorCif.SinCoincidencia, "ContratoAcceso.SinCoincidenciaCif")]
    [InlineData(ResultadoVinculoPorCif.CifModificado, "ContratoAcceso.CifModificado")]
    [InlineData(ResultadoVinculoPorCif.YaVinculado, "ContratoAcceso.TenantContratistaYaVinculado")]
    [InlineData(ResultadoVinculoPorCif.ConflictoVersion, ConcurrenciaOptimista.CodigoConflicto)]
    [InlineData(ResultadoVinculoPorCif.LimiteSuperado, "CotejoCif.LimiteSuperado")]
    [InlineData(ResultadoVinculoPorCif.Denegado, "Inbound.SinCapacidad")]
    public async Task Traduce_la_respuesta_del_adaptador_y_le_pasa_el_contrato_su_Version_y_el_CIF_confirmado(ResultadoVinculoPorCif respuesta, string? error)
    {
        var vinculo = new VinculoFalso(respuesta);

        var resultado = await PorCif(vinculo).Handle(new VincularTenantContratistaCommand(_contrato.Id, _contrato.Version, CifConfirmado), CancellationToken.None);

        vinculo.Llamadas.Should().Equal((_contrato.Id, _contrato.Version, CifConfirmado));
        if (error is null)
            resultado.EsExitoso.Should().BeTrue();
        else
            resultado.Error.Codigo.Should().Be(error == "Inbound.SinCapacidad" ? AutorizacionInboundErrores.SinCapacidad.Codigo : error);
    }

    [Fact]
    public async Task Sin_capacidad_o_desde_el_portal_no_llama_a_la_funcion()
    {
        var vinculo = new VinculoFalso(ResultadoVinculoPorCif.Vinculado);

        var sinCapacidad = await PorCif(vinculo, autorizacion: new AutorizacionInboundSoloCon(CapacidadInbound.LeerInbound))
            .Handle(new VincularTenantContratistaCommand(_contrato.Id, _contrato.Version, CifConfirmado), CancellationToken.None);
        var portal = await PorCif(vinculo, Portal()).Handle(new VincularTenantContratistaCommand(_contrato.Id, _contrato.Version, CifConfirmado), CancellationToken.None);

        sinCapacidad.Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        portal.Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        vinculo.Llamadas.Should().BeEmpty();
    }

    [Fact]
    public async Task Fuera_de_cartera_responde_como_si_el_contrato_no_existiera_y_no_llama_a_la_funcion()
    {
        var vinculo = new VinculoFalso(ResultadoVinculoPorCif.Vinculado);

        var fueraDeCartera = await PorCif(vinculo, FueraDeCartera()).Handle(new VincularTenantContratistaCommand(_contrato.Id, _contrato.Version, CifConfirmado), CancellationToken.None);
        var inexistente = await PorCif(vinculo).Handle(new VincularTenantContratistaCommand(Guid.NewGuid(), Guid.Empty, CifConfirmado), CancellationToken.None);

        fueraDeCartera.Error.Codigo.Should().Be("ContratoAcceso.NoEncontrado");
        fueraDeCartera.Error.Should().Be(inexistente.Error);
        vinculo.Llamadas.Should().BeEmpty();
    }

    [Fact]
    public async Task Ya_vinculado_u_otra_Version_se_responden_sin_cotejar()
    {
        var vinculo = new VinculoFalso(ResultadoVinculoPorCif.Vinculado);
        var vinculado = Contrato(_empresaContratista, Guid.NewGuid());

        var yaVinculado = await PorCif(vinculo).Handle(new VincularTenantContratistaCommand(vinculado.Id, vinculado.Version, CifConfirmado), CancellationToken.None);
        var otraVersion = await PorCif(vinculo).Handle(new VincularTenantContratistaCommand(_contrato.Id, Guid.NewGuid(), CifConfirmado), CancellationToken.None);

        yaVinculado.Error.Codigo.Should().Be("ContratoAcceso.TenantContratistaYaVinculado");
        otraVersion.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        vinculo.Llamadas.Should().BeEmpty("ni cuentan para los límites del cotejo ni dejan traza");
    }

    [Fact]
    public async Task Sin_version_vista_se_comprueba_la_cartera_y_no_se_coteja_ni_se_bloquea_la_empresa()
    {
        var vinculo = new VinculoFalso(ResultadoVinculoPorCif.Vinculado);
        var porCif = new VincularTenantContratistaCommand(_contrato.Id, Guid.Empty, CifConfirmado);
        var atajo = new VincularComoEnContratoCommand(_contrato.Id, Guid.Empty, CifConfirmado);

        (await PorCif(vinculo, FueraDeCartera()).Handle(porCif, CancellationToken.None)).Error.Should().Be(VinculoTenantContratistaErrores.NoEncontrado);
        (await Atajo(FueraDeCartera()).Handle(atajo, CancellationToken.None)).Error.Should().Be(VinculoTenantContratistaErrores.NoEncontrado);
        (await PorCif(vinculo).Handle(porCif, CancellationToken.None)).Error.Codigo.Should().Be("ContratoAcceso.VersionRequerida");
        (await Atajo().Handle(atajo, CancellationToken.None)).Error.Codigo.Should().Be("ContratoAcceso.VersionRequerida");
        vinculo.Llamadas.Should().BeEmpty();
        _bloqueo.Empresas.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    /// <summary>
    /// R3-02 (Chris, 2026-12-10): un contrato Cancelado o Finalizado no se vincula por CIF, tampoco el Suspendido finalizado,
    /// que se muestra Finalizado. Se responde antes de llamar a la función: ni coteja ni cuenta para los límites.
    /// </summary>
    [Theory]
    [InlineData("Finalizado")]
    [InlineData("Cancelado")]
    [InlineData("SuspendidoFinalizado")]
    public async Task Un_contrato_cerrado_no_se_vincula_ni_llama_a_la_funcion(string caso)
    {
        var vinculo = new VinculoFalso(ResultadoVinculoPorCif.Vinculado);
        var cierre = new DateOnly(2026, 6, 1);
        switch (caso)
        {
            case "Finalizado":
                _contrato.Finalizar(cierre, cierre);
                break;
            case "Cancelado":
                _contrato.Cancelar(new DateOnly(2026, 2, 1), tieneActividad: false);
                break;
            default:
                _contrato.Suspender();
                _contrato.Finalizar(cierre, cierre);
                break;
        }

        var resultado = await PorCif(vinculo).Handle(new VincularTenantContratistaCommand(_contrato.Id, _contrato.Version, CifConfirmado), CancellationToken.None);

        resultado.Error.Should().Be(VinculoTenantContratistaErrores.ContratoCerrado);
        resultado.Error.Codigo.Should().Be("ContratoAcceso.YaCerrado");
        vinculo.Llamadas.Should().BeEmpty("un contrato cerrado no coteja ni gasta límites");
    }

    [Theory]
    [InlineData("PendienteDeConfirmar")]
    [InlineData("Activo")]
    [InlineData("Suspendido")]
    public async Task Un_contrato_abierto_sin_vincular_llega_a_la_funcion(string caso)
    {
        var vinculo = new VinculoFalso(ResultadoVinculoPorCif.Vinculado);
        var contrato = _contrato;
        if (caso == "PendienteDeConfirmar")
        {
            contrato = ContratoAcceso.Crear(_clienteEmpresarial, Guid.NewGuid(), _empresaContratista, new DateOnly(2026, 3, 1), null, null,
                pendienteDeConfirmar: true);
            _repositorio.Agregar(contrato);
        }
        else if (caso == "Suspendido")
            contrato.Suspender();

        var resultado = await PorCif(vinculo).Handle(new VincularTenantContratistaCommand(contrato.Id, contrato.Version, CifConfirmado), CancellationToken.None);

        contrato.EstadoEfectivo.ToString().Should().Be(caso);
        resultado.EsExitoso.Should().BeTrue();
        vinculo.Llamadas.Should().Equal((contrato.Id, contrato.Version, CifConfirmado));
    }

    [Fact]
    public async Task Ya_vinculado_con_otra_Version_es_ya_vinculado_y_no_conflicto()
    {
        var vinculo = new VinculoFalso(ResultadoVinculoPorCif.Vinculado);
        var vinculado = Contrato(_empresaContratista, Guid.NewGuid());
        var otraVersion = Guid.NewGuid();
        vinculado.Version.Should().NotBe(otraVersion);

        var porCif = await PorCif(vinculo).Handle(new VincularTenantContratistaCommand(vinculado.Id, otraVersion, CifConfirmado), CancellationToken.None);
        var atajo = await Atajo().Handle(new VincularComoEnContratoCommand(vinculado.Id, otraVersion, CifConfirmado), CancellationToken.None);

        porCif.Error.Should().Be(VinculoTenantContratistaErrores.YaVinculado, "maqueta de Vincular, n.º 14: resultado propio, antes que la Version");
        atajo.Error.Should().Be(VinculoTenantContratistaErrores.YaVinculado);
        vinculo.Llamadas.Should().BeEmpty();
        _elegibilidad.Consultas.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task El_atajo_copia_el_Tenant_TEC_del_contrato_vinculado_mas_reciente_con_la_misma_Empresa_contratista()
    {
        var antiguo = Guid.NewGuid();
        var reciente = Guid.NewGuid();
        Contrato(_empresaContratista, antiguo, new DateOnly(2025, 1, 1));
        var referencia = Contrato(_empresaContratista, reciente, new DateOnly(2026, 1, 1));

        var resultado = await Atajo().Handle(new VincularComoEnContratoCommand(_contrato.Id, _contrato.Version, CifConfirmado), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        _contrato.TenantContratistaId.Should().Be(reciente, "maqueta de Vincular, n.º 3: con varios contratos, el más reciente");
        _elegibilidad.Consultas.Should().Equal(referencia.Id);
        _unitOfWork.VecesGuardado.Should().Be(1);
    }

    /// <summary>
    /// R3-02 en el atajo (extensión de la coordinación del 2026-12-11 de la decisión de Chris sobre el CIF): con una referencia vigente y elegible, el atajo tampoco vincula un
    /// contrato Cancelado o Finalizado, ni el Suspendido finalizado; el mismo error que el vínculo por CIF, sin consultar la
    /// elegibilidad ni guardar. Control: el Suspendido sin cierre se vincula.
    /// </summary>
    [Theory]
    [InlineData("Finalizado", false)]
    [InlineData("Cancelado", false)]
    [InlineData("SuspendidoFinalizado", false)]
    [InlineData("Suspendido", true)]
    public async Task El_atajo_no_vincula_un_contrato_cerrado(string caso, bool abierto)
    {
        var tenantTec = Guid.NewGuid();
        Contrato(_empresaContratista, tenantTec, new DateOnly(2026, 1, 1));
        var cierre = new DateOnly(2026, 6, 1);
        switch (caso)
        {
            case "Finalizado":
                _contrato.Finalizar(cierre, cierre);
                break;
            case "Cancelado":
                _contrato.Cancelar(new DateOnly(2026, 2, 1), tieneActividad: false);
                break;
            case "SuspendidoFinalizado":
                _contrato.Suspender();
                _contrato.Finalizar(cierre, cierre);
                break;
            default:
                _contrato.Suspender();
                break;
        }

        var resultado = await Atajo().Handle(new VincularComoEnContratoCommand(_contrato.Id, _contrato.Version, CifConfirmado), CancellationToken.None);

        if (abierto)
        {
            resultado.EsExitoso.Should().BeTrue();
            _contrato.TenantContratistaId.Should().Be(tenantTec);
            return;
        }

        resultado.Error.Should().Be(VinculoTenantContratistaErrores.ContratoCerrado);
        _contrato.TenantContratistaId.Should().BeNull();
        _elegibilidad.Consultas.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task El_atajo_con_un_Tenant_TEC_de_referencia_que_ya_no_es_elegible_responde_sin_coincidencia_y_no_escribe()
    {
        var referencia = Contrato(_empresaContratista, Guid.NewGuid(), new DateOnly(2026, 1, 1));
        var noElegible = new ElegibilidadFalsa(elegible: false);
        var resultado = await Atajo(elegibilidad: noElegible).Handle(new VincularComoEnContratoCommand(_contrato.Id, _contrato.Version, CifConfirmado), CancellationToken.None);

        resultado.Error.Should().Be(VinculoTenantContratistaErrores.SinCoincidencia,
            "la misma respuesta que daría el vínculo por CIF para ese Tenant TEC, sin decir por qué");
        noElegible.Consultas.Should().Equal(referencia.Id);
        _contrato.TenantContratistaId.Should().BeNull();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task El_atajo_no_usa_otra_Empresa_contratista_ni_un_contrato_sin_vincular_o_fuera_de_cartera()
    {
        Contrato(Guid.NewGuid(), Guid.NewGuid()); // vinculado, pero con otra Empresa contratista
        Contrato(_empresaContratista); // misma Empresa contratista, sin vincular
        // Un contrato de otro Tenant TCE no llega aquí: lo excluye la RLS, que no existe en este doble. Lo mide la integración
        // (VinculoContratoPorCifBajoRuntimeTests, el predicado del atajo con una referencia de otro Tenant TCE).
        // Fuera de cartera: de otro Cliente empresarial.
        var otroCliente = ContratoAcceso.Crear(Guid.NewGuid(), Guid.NewGuid(), _empresaContratista, new DateOnly(2026, 3, 1), null, null);
        otroCliente.VincularTenantContratista(Guid.NewGuid());
        _repositorio.Agregar(otroCliente);
        _contexto.ListaContratos.Add(otroCliente);
        var cartera = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [_clienteEmpresarial]);

        var resultado = await Atajo(cartera).Handle(new VincularComoEnContratoCommand(_contrato.Id, _contrato.Version, CifConfirmado), CancellationToken.None);
        var contratoFuera = await Atajo(FueraDeCartera()).Handle(new VincularComoEnContratoCommand(_contrato.Id, _contrato.Version, CifConfirmado), CancellationToken.None);

        resultado.Error.Should().Be(VincularComoEnContratoCommandHandler.SinReferencia);
        contratoFuera.Error.Should().Be(VinculoTenantContratistaErrores.NoEncontrado);
        _contrato.TenantContratistaId.Should().BeNull();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task El_atajo_sin_capacidad_desde_el_portal_ya_vinculado_o_con_otra_Version_no_escribe()
    {
        Contrato(_empresaContratista, Guid.NewGuid());
        var vinculado = Contrato(_empresaContratista, Guid.NewGuid());

        var sinCapacidad = await Atajo(autorizacion: new AutorizacionInboundSoloCon(CapacidadInbound.LeerInbound))
            .Handle(new VincularComoEnContratoCommand(_contrato.Id, _contrato.Version, CifConfirmado), CancellationToken.None);
        var portal = await Atajo(Portal()).Handle(new VincularComoEnContratoCommand(_contrato.Id, _contrato.Version, CifConfirmado), CancellationToken.None);
        var otraVersion = await Atajo().Handle(new VincularComoEnContratoCommand(_contrato.Id, Guid.NewGuid(), CifConfirmado), CancellationToken.None);
        var yaVinculado = await Atajo().Handle(new VincularComoEnContratoCommand(vinculado.Id, vinculado.Version, CifConfirmado), CancellationToken.None);

        sinCapacidad.Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        portal.Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        otraVersion.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        yaVinculado.Error.Should().Be(VinculoTenantContratistaErrores.YaVinculado, "maqueta de Vincular, n.º 14: resultado propio");
        _contrato.TenantContratistaId.Should().BeNull();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task La_referencia_del_atajo_es_la_que_usaria_el_Command_y_nada_fuera_de_cartera_o_desde_el_portal()
    {
        Contrato(_empresaContratista, Guid.NewGuid(), new DateOnly(2025, 1, 1));
        var reciente = Contrato(_empresaContratista, Guid.NewGuid(), new DateOnly(2026, 1, 1));
        Contrato(Guid.NewGuid(), Guid.NewGuid(), new DateOnly(2026, 6, 1));
        ObtenerContratosReferenciaVinculoQueryHandler Query(AlcanceDatosServiceFalso alcance) =>
            new(_contexto, alcance, new AutorizacionInboundQuePermite());

        var referencia = await Query(new AlcanceDatosServiceFalso()).Handle(new ObtenerContratosReferenciaVinculoQuery(_contrato.Id), CancellationToken.None);
        var deUnVinculado = await Query(new AlcanceDatosServiceFalso()).Handle(new ObtenerContratosReferenciaVinculoQuery(reciente.Id), CancellationToken.None);
        var fueraDeCartera = await Query(FueraDeCartera()).Handle(new ObtenerContratosReferenciaVinculoQuery(_contrato.Id), CancellationToken.None);
        var portal = await Query(Portal()).Handle(new ObtenerContratosReferenciaVinculoQuery(_contrato.Id), CancellationToken.None);

        referencia!.Id.Should().Be(reciente.Id);
        deUnVinculado.Should().BeNull();
        fueraDeCartera.Should().BeNull();
        portal.Should().BeNull();
    }
    // ── «Solo vigentes» (DECISION_LOG 2026-12-06): la referencia del atajo, vinculada y no finalizada, leída bajo el bloqueo ──

    private Task<ContratoReferenciaVinculoDto?> ReferenciaQueEnsenaLaPantalla(Guid contrato) =>
        new ObtenerContratosReferenciaVinculoQueryHandler(_contexto, new AlcanceDatosServiceFalso(), new AutorizacionInboundQuePermite())
            .Handle(new ObtenerContratosReferenciaVinculoQuery(contrato), CancellationToken.None);

    private ContratoAcceso ReferenciaEnEstadoFinal(string estado, DateOnly inicio)
    {
        var contrato = ContratoAcceso.Crear(
            _clienteEmpresarial, Guid.NewGuid(), _empresaContratista, inicio, null, null, pendienteDeConfirmar: estado == "Rechazado");
        contrato.VincularTenantContratista(Guid.NewGuid());
        switch (estado)
        {
            case "Finalizado": contrato.Finalizar(inicio.AddDays(30)); break;
            case "Cancelado": contrato.Cancelar(inicio.AddDays(-1), tieneActividad: false); break;
            case "Rechazado": contrato.RechazarPorTenantContratista(); break;
            default: throw new ArgumentOutOfRangeException(nameof(estado), estado, null);
        }
        contrato.EstadoEfectivo.ToString().Should().Be(estado, "el doble tiene que dejar el estado que nombra");
        _repositorio.Agregar(contrato);
        _contexto.ListaContratos.Add(contrato);
        return contrato;
    }

    [Theory]
    [InlineData("Finalizado")]
    [InlineData("Cancelado")]
    [InlineData("Rechazado")]
    public async Task Con_una_referencia_en_estado_final_el_atajo_no_copia_el_vinculo_y_la_pantalla_no_lo_ofrece(string estado)
    {
        ReferenciaEnEstadoFinal(estado, new DateOnly(2026, 1, 1));

        var resultado = await Atajo().Handle(new VincularComoEnContratoCommand(_contrato.Id, _contrato.Version, CifConfirmado), CancellationToken.None);
        var referencia = await ReferenciaQueEnsenaLaPantalla(_contrato.Id);

        resultado.Error.Should().Be(VincularComoEnContratoCommandHandler.SinReferencia,
            "sin referencia vigente se busca por CIF: el CIF pudo corregirse después de que terminara (#198)");
        referencia.Should().BeNull();
        _contrato.TenantContratistaId.Should().BeNull();
        _elegibilidad.Consultas.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Con_varias_referencias_vigentes_el_atajo_copia_la_mas_reciente_y_salta_una_finalizada_posterior()
    {
        Contrato(_empresaContratista, Guid.NewGuid(), new DateOnly(2025, 1, 1));
        var suspendida = Guid.NewGuid();
        var vigente = Contrato(_empresaContratista, suspendida, new DateOnly(2026, 1, 1));
        vigente.Suspender();
        ReferenciaEnEstadoFinal("Finalizado", new DateOnly(2026, 6, 1));

        var referencia = await ReferenciaQueEnsenaLaPantalla(_contrato.Id);
        var resultado = await Atajo().Handle(new VincularComoEnContratoCommand(_contrato.Id, _contrato.Version, CifConfirmado), CancellationToken.None);

        referencia!.Id.Should().Be(vigente.Id, "la pantalla enseña la referencia que usará el Command");
        resultado.EsExitoso.Should().BeTrue();
        _contrato.TenantContratistaId.Should().Be(suspendida, "Suspendido sin cierre real no es un estado final");
        _elegibilidad.Consultas.Should().Equal(vigente.Id);
        _bloqueo.Empresas.Should().Equal(_empresaContratista);
        _unitOfWork.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public async Task Si_la_referencia_se_finaliza_mientras_espera_el_bloqueo_responde_sin_referencia_y_no_escribe()
    {
        var referencia = Contrato(_empresaContratista, Guid.NewGuid(), new DateOnly(2026, 1, 1));
        _bloqueo.AlTomarElBloqueo = () => referencia.Finalizar(new DateOnly(2026, 2, 1));

        var resultado = await Atajo().Handle(new VincularComoEnContratoCommand(_contrato.Id, _contrato.Version, CifConfirmado), CancellationToken.None);

        resultado.Error.Should().Be(VincularComoEnContratoCommandHandler.SinReferencia,
            "la referencia se lee después de tomar el bloqueo, no antes");
        _bloqueo.Empresas.Should().Equal(_empresaContratista);
        _contrato.TenantContratistaId.Should().BeNull();
        _elegibilidad.Consultas.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Theory]
    [InlineData(ResultadoVinculoPorCif.Vinculado)]
    [InlineData(ResultadoVinculoPorCif.SinCoincidencia)]
    public async Task El_vinculo_por_CIF_no_revela_el_resultado_si_se_perdio_la_Asignacion_de_Cartera(ResultadoVinculoPorCif respuesta)
    {
        var alcance = new AlcanceMemoizadoRevocableFalso(new AlcanceDatosServiceFalso(), FueraDeCartera());
        var vinculo = new VinculoFalso(respuesta) { AlTomarElBloqueo = alcance.Revocar };

        var resultado = await PorCif(vinculo, alcance).Handle(new(_contrato.Id, _contrato.Version, CifConfirmado), default);

        resultado.Error.Should().Be(VinculoTenantContratistaErrores.NoEncontrado);
        alcance.Invalidaciones.Should().Be(1);
        vinculo.Llamadas.Should().ContainSingle();
    }

    [Fact]
    public async Task Con_la_cartera_revocada_al_tomar_el_bloqueo_responde_como_fuera_de_cartera_y_no_escribe()
    {
        Contrato(_empresaContratista, Guid.NewGuid(), new DateOnly(2026, 1, 1));
        var alcance = new AlcanceMemoizadoRevocableFalso(new AlcanceDatosServiceFalso(), FueraDeCartera());
        _bloqueo.AlTomarElBloqueo = alcance.Revocar;

        var resultado = await Atajo(alcance).Handle(new VincularComoEnContratoCommand(_contrato.Id, _contrato.Version, CifConfirmado), CancellationToken.None);

        resultado.Error.Should().Be(VinculoTenantContratistaErrores.NoEncontrado, "la cartera se comprueba otra vez bajo el bloqueo (issue #2118)");
        alcance.Invalidaciones.Should().Be(1);
        _contrato.TenantContratistaId.Should().BeNull();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Sin_capacidad_desde_el_portal_fuera_de_cartera_o_inexistente_no_toma_el_bloqueo()
    {
        Contrato(_empresaContratista, Guid.NewGuid(), new DateOnly(2026, 1, 1));

        var sinCapacidad = await Atajo(autorizacion: new AutorizacionInboundSoloCon(CapacidadInbound.LeerInbound))
            .Handle(new VincularComoEnContratoCommand(_contrato.Id, _contrato.Version, CifConfirmado), CancellationToken.None);
        var portal = await Atajo(Portal()).Handle(new VincularComoEnContratoCommand(_contrato.Id, _contrato.Version, CifConfirmado), CancellationToken.None);
        var fueraDeCartera = await Atajo(FueraDeCartera()).Handle(new VincularComoEnContratoCommand(_contrato.Id, _contrato.Version, CifConfirmado), CancellationToken.None);
        var inexistente = await Atajo().Handle(new VincularComoEnContratoCommand(Guid.NewGuid(), Guid.Empty, CifConfirmado), CancellationToken.None);

        sinCapacidad.Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        portal.Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        fueraDeCartera.Error.Should().Be(VinculoTenantContratistaErrores.NoEncontrado);
        inexistente.Error.Should().Be(fueraDeCartera.Error);
        _bloqueo.Empresas.Should().BeEmpty("no se bloquea la Empresa de un contrato que el actor no puede vincular");
        _contrato.TenantContratistaId.Should().BeNull();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    /// <summary>
    /// La frontera de «vigente» del atajo es la de la guarda del CIF: para un contrato vinculado por su Empresa contratista y
    /// sin participaciones, <see cref="ContratoVinculadoSinFinalizar.ReferenciaDelAtajo"/> y
    /// <see cref="ContratoVinculadoSinFinalizar.ConEmpresaContratista"/> dicen lo mismo, y lo que dicen es «estado efectivo no
    /// final». Incluye los dos bordes: Pendiente de confirmar vale; Activo o Suspendido con cierre real (dato del relevo) no.
    /// </summary>
    [Theory]
    [InlineData("PendienteDeConfirmar", true)]
    [InlineData("Activo", true)]
    [InlineData("Suspendido", true)]
    [InlineData("ActivoConCierreReal", false)]
    [InlineData("SuspendidoConCierreReal", false)]
    [InlineData("Finalizado", false)]
    [InlineData("Cancelado", false)]
    [InlineData("Rechazado", false)]
    public async Task La_referencia_del_atajo_tiene_la_misma_frontera_que_la_guarda_del_CIF(string caso, bool vigente)
    {
        var inicio = new DateOnly(2026, 1, 1);
        var referencia = ContratoAcceso.Crear(
            _clienteEmpresarial, Guid.NewGuid(), _empresaContratista, inicio, null, null,
            pendienteDeConfirmar: caso is "PendienteDeConfirmar" or "Rechazado");
        referencia.VincularTenantContratista(Guid.NewGuid());
        switch (caso)
        {
            case "Suspendido": referencia.Suspender(); break;
            case "ActivoConCierreReal": FijarCierreReal(referencia, inicio.AddDays(30)); break;
            case "SuspendidoConCierreReal": referencia.Suspender(); FijarCierreReal(referencia, inicio.AddDays(30)); break;
            case "Finalizado": referencia.Finalizar(inicio.AddDays(30)); break;
            case "Cancelado": referencia.Cancelar(inicio.AddDays(-1), tieneActividad: false); break;
            case "Rechazado": referencia.RechazarPorTenantContratista(); break;
        }
        _repositorio.Agregar(referencia);
        _contexto.ListaContratos.Add(referencia);
        var esFinal = referencia.EstadoEfectivo is EstadoContratoAcceso.Finalizado or EstadoContratoAcceso.Cancelado or EstadoContratoAcceso.Rechazado;
        esFinal.Should().Be(!vigente, "el caso tiene que dejar el estado efectivo que nombra");

        var lista = new[] { referencia }.AsQueryable();
        lista.Any(ContratoVinculadoSinFinalizar.ReferenciaDelAtajo(_empresaContratista)).Should().Be(vigente);
        lista.Any(ContratoVinculadoSinFinalizar.ConEmpresaContratista(_empresaContratista)).Should().Be(vigente, "la misma frontera que la guarda del CIF");
        var resultado = await Atajo().Handle(new VincularComoEnContratoCommand(_contrato.Id, _contrato.Version, CifConfirmado), CancellationToken.None);
        if (vigente)
            resultado.EsExitoso.Should().BeTrue();
        else
            resultado.Error.Should().Be(VincularComoEnContratoCommandHandler.SinReferencia);
    }

    /// <summary>
    /// El CIF de una subcontratista dice en qué límite cuentan sus Trabajadores, que el Tenant propietario del contrato no ve:
    /// no se cambia mientras esté activa en un contrato vinculado, sin finalizar y con algún límite.
    /// </summary>
    [Theory]
    [InlineData("LimitePorEmpresa", true)]
    [InlineData("LimitePorSubcontratista", true)]
    [InlineData("SinLimites", false)]
    [InlineData("SinVincular", false)]
    [InlineData("Finalizado", false)]
    [InlineData("Retirada", false)]
    [InlineData("Eliminada", false)]
    public void El_CIF_de_una_subcontratista_activa_no_se_cambia_si_el_contrato_tiene_limites(string caso, bool bloqueado)
    {
        var inicio = new DateOnly(2026, 1, 1);
        var subcontratista = Guid.NewGuid();
        var contrato = ContratoAcceso.Crear(_clienteEmpresarial, Guid.NewGuid(), _empresaContratista, inicio, null, null);
        if (caso != "SinVincular")
            contrato.VincularTenantContratista(Guid.NewGuid());
        var padre = contrato.Participaciones.Single();
        var hija = contrato.AnadirParticipacion(subcontratista, inicio, participacionPadreId: padre.Id);
        if (caso != "SinLimites")
            typeof(ContratoAcceso).GetProperty(caso == "LimitePorSubcontratista"
                ? nameof(ContratoAcceso.CupoTrabajadoresSubcontratista) : nameof(ContratoAcceso.CupoTrabajadores))!.SetValue(contrato, 5);
        if (caso == "Retirada")
            typeof(ParticipacionContratoAcceso).GetProperty(nameof(ParticipacionContratoAcceso.Estado))!
                .SetValue(hija, EstadoParticipacionContrato.Retirada);
        if (caso == "Eliminada")
            typeof(CaeManager.Domain.Common.EntidadBase).GetProperty(nameof(CaeManager.Domain.Common.EntidadBase.EstaEliminado))!.SetValue(hija, true);
        if (caso == "Finalizado")
            contrato.Finalizar(inicio.AddDays(30));

        var lista = new[] { contrato }.AsQueryable();
        lista.Any(ContratoVinculadoSinFinalizar.ConSubcontratistaYLimite(subcontratista)).Should().Be(bloqueado);
        lista.Any(ContratoVinculadoSinFinalizar.ConSubcontratistaYLimite(_empresaContratista)).Should().BeFalse("no es subcontratista");
        lista.Any(ContratoVinculadoSinFinalizar.ConEmpresaContratista(subcontratista)).Should().BeFalse("control: la guarda del vínculo no la ve");
    }

    /// <summary>
    /// La referencia del atajo es un subconjunto de la guarda del CIF: la rama del contrato, sin la de participación. Un
    /// contrato vigente de otra Empresa contratista, vinculado con el Tenant TEC de esa otra Empresa, en el que la Empresa
    /// contratista del atajo tiene una participación Activa y vinculada, bloquea el CIF de esta (la guarda lo ve), pero no
    /// sirve de referencia: el atajo copiaría el Tenant TEC del contrato, que es el de la otra Empresa.
    /// </summary>
    [Fact]
    public async Task Un_contrato_de_otra_Empresa_con_una_participacion_vinculada_bloquea_el_CIF_pero_no_es_referencia()
    {
        var tenantTecDeLaOtra = Guid.NewGuid();
        var deLaOtra = Contrato(Guid.NewGuid(), tenantTecDeLaOtra, inicio: new DateOnly(2026, 2, 1));
        var participacion = deLaOtra.AnadirParticipacion(_empresaContratista, new DateOnly(2026, 2, 15));
        // El dominio solo refleja el vínculo en las participaciones de la primera Empresa contratista: aquí, a mano.
        typeof(ParticipacionContratoAcceso).GetProperty(nameof(ParticipacionContratoAcceso.TenantContratistaId))!
            .SetValue(participacion, Guid.NewGuid());
        participacion.Estado.Should().Be(EstadoParticipacionContrato.Activa);

        var lista = new[] { deLaOtra }.AsQueryable();
        lista.Any(ContratoVinculadoSinFinalizar.ConEmpresaContratista(_empresaContratista)).Should().BeTrue("la participación vinculada bloquea el CIF");
        lista.Any(ContratoVinculadoSinFinalizar.ReferenciaDelAtajo(_empresaContratista)).Should().BeFalse("la rama de participación no da referencia");
        var resultado = await Atajo().Handle(new VincularComoEnContratoCommand(_contrato.Id, _contrato.Version, CifConfirmado), CancellationToken.None);

        resultado.Error.Should().Be(VincularComoEnContratoCommandHandler.SinReferencia);
        _contrato.TenantContratistaId.Should().BeNull("nunca con el Tenant TEC de otra Empresa contratista");
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    // El relevo de versiones dejó contratos Activos o Suspendidos con cierre real (su estado efectivo es Finalizado); ningún
    // método del dominio los crea hoy.
    private static void FijarCierreReal(ContratoAcceso contrato, DateOnly cierre) =>
        typeof(ContratoAcceso).GetProperty(nameof(ContratoAcceso.FechaCierreReal))!.SetValue(contrato, cierre);

    /// <summary>Ejecuta la operación en el acto; <see cref="AlTomarElBloqueo"/> simula lo que confirmó otra transacción mientras se esperaba.</summary>
    internal sealed class BloqueoEmpresaFalso : IBloqueoEmpresaContratistaDelAtajo
    {
        public List<Guid> Empresas { get; } = [];

        public Action? AlTomarElBloqueo { get; set; }

        public Task<bool> CoincideCifAsync(Guid empresaContratistaId, string cifConfirmado, CancellationToken cancellationToken) =>
            Task.FromResult(cifConfirmado == CifConfirmado);

        public Task<Result> EjecutarConEmpresaBloqueadaAsync(
            Guid empresaContratistaId, Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken = default)
        {
            Empresas.Add(empresaContratistaId);
            AlTomarElBloqueo?.Invoke();
            return operacion(cancellationToken);
        }
    }
    internal sealed class VinculoFalso(ResultadoVinculoPorCif respuesta) : IVinculoContratoPorCif
    {
        public List<(Guid, Guid, string)> Llamadas { get; } = [];

        public Action? AlTomarElBloqueo { get; init; }

        public async Task<ResultadoVinculoPorCif> VincularAsync(Guid contratoAccesoId, Guid version, string cifConfirmado,
            Func<CancellationToken, Task<bool>> revalidarCartera, CancellationToken cancellationToken = default)
        {
            Llamadas.Add((contratoAccesoId, version, cifConfirmado));
            AlTomarElBloqueo?.Invoke();
            return await revalidarCartera(cancellationToken) ? respuesta : ResultadoVinculoPorCif.FueraDeCartera;
        }
    }

    internal sealed class ElegibilidadFalsa(bool elegible) : ITenantTecDeReferenciaElegible
    {
        public List<Guid> Consultas { get; } = [];

        public Task<bool> EsElegibleAsync(Guid contratoReferenciaId, CancellationToken cancellationToken = default)
        {
            Consultas.Add(contratoReferenciaId);
            return Task.FromResult(elegible);
        }
    }

    private sealed class AutorizacionInboundSoloCon(CapacidadInbound concedida) : IAutorizacionInbound
    {
        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken) => Task.FromResult(capacidad == concedida);
    }
}
