using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.MarcarNoAplicaRequisito;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Inbound.Requisitos;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

/// <summary>
/// B-16: el «No aplica» solo se marca sobre un requisito que el contrato de acceso exige, el de una plantilla activa que le
/// alcanza por su Centro, por las exigencias de su Cliente empresarial, por una de sus Actividades o por uno de sus riesgos
/// Validados (<c>PlantillasQueAlcanzanContrato</c>). Uno ajeno al contrato responde como si no existiera y no guarda nada. Los
/// datos son ficticios.
/// </summary>
public class MarcarNoAplicaRequisitoDelContratoTests
{
    // Martes 17/11/2026, 11:00 en Madrid (10:00 UTC).
    private static readonly DateTimeOffset Ahora = new(2026, 11, 17, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly Hoy = new(2026, 11, 17);

    private readonly Guid _cliente = Guid.NewGuid();
    private readonly Guid _centro = Guid.NewGuid();
    private readonly Guid _usuario = Guid.NewGuid();
    private readonly ContratoAccesoRepositorioFalso _contratos = new();
    private readonly ContratosAccesoQueryContextFalso _contratosConsulta = new();
    private readonly PlantillaRequisitosRepositorioFalso _plantillas = new();
    private readonly PlantillasRequisitosQueryContextFalso _plantillasConsulta;
    private readonly ExcepcionesFalsas _excepciones;
    private readonly DocumentosQueryContextFalso _documentos = new();
    private readonly UnitOfWorkFalso _unitOfWork = new();
    private readonly ContratoAcceso _contrato;
    private readonly TipoDocumento _formacion;
    private readonly Documento _respaldo;
    private readonly ActividadCatalogo _soldadura = new("soldadura-b16c", "Soldadura");
    private readonly RiesgoCatalogo _altura = RiesgoCatalogo.Nuevo("trabajos-en-altura-b16c", "Trabajos en altura");

    public MarcarNoAplicaRequisitoDelContratoTests()
    {
        _plantillasConsulta = new PlantillasRequisitosQueryContextFalso(_plantillas);
        _excepciones = new ExcepcionesFalsas(_plantillasConsulta.Excepciones);
        _contrato = ContratoAcceso.Crear(_cliente, _centro, Guid.NewGuid(), new DateOnly(2026, 1, 1), null, null);
        _contrato.VincularTenantContratista(Guid.NewGuid());
        _contratos.Agregar(_contrato);
        _contratosConsulta.ListaContratos.Add(_contrato);

        _formacion = new TipoDocumento("Carné de operador de plataforma elevadora", 12, aplicaVencimientoAutomatico: true, orden: 1,
            AmbitoAplicacion.Trabajador, sensibilidad: SensibilidadDocumental.DatosPersonales);
        _formacion.EstablecerGrupo(GrupoTipoDocumento.HabilitacionesYOficios);

        _respaldo = Documento.DeEmpresa(_cliente, Guid.NewGuid(), new DateOnly(2026, 11, 1), VigenciaDocumento.NoCaduca, "respaldo.pdf");
        _documentos.ListaDocumentos.Add(_respaldo);
    }

    [Theory]
    [InlineData("de su Centro")]
    [InlineData("de las exigencias de su Cliente empresarial")]
    [InlineData("de una de sus Actividades")]
    [InlineData("de uno de sus riesgos Validados")]
    public async Task Marcar_un_requisito_de_una_plantilla_que_alcanza_al_contrato_se_admite(string caso)
    {
        var plantilla = caso switch
        {
            "de su Centro" => PlantillaRequisitos.ParaCentro(_centro),
            "de las exigencias de su Cliente empresarial" => PlantillaRequisitos.ParaExigenciasDe(_cliente),
            "de una de sus Actividades" => ConActividad(PlantillaRequisitos.ParaActividad(_soldadura)),
            _ => ConRiesgo(PlantillaRequisitos.ParaRiesgo(_altura), validado: true),
        };
        var requisito = Requisito(plantilla);

        var resultado = await Marcar().Handle(Peticion(requisito), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue(resultado.Error.Mensaje);
        _plantillasConsulta.Excepciones.Should().ContainSingle().Which.RequisitoId.Should().Be(requisito.Id);
        _unitOfWork.VecesGuardado.Should().Be(1);
    }

    [Theory]
    [InlineData("de otro Centro")]
    [InlineData("de las exigencias de otro Cliente empresarial")]
    [InlineData("de una Actividad que el contrato no tiene")]
    [InlineData("de un riesgo del contrato sin validar")]
    [InlineData("de un riesgo que el contrato no tiene")]
    public async Task Marcar_un_requisito_visible_pero_ajeno_al_contrato_responde_como_si_no_existiera(string caso)
    {
        var plantilla = caso switch
        {
            "de otro Centro" => PlantillaRequisitos.ParaCentro(Guid.NewGuid()),
            "de las exigencias de otro Cliente empresarial" => PlantillaRequisitos.ParaExigenciasDe(Guid.NewGuid()),
            "de una Actividad que el contrato no tiene" => PlantillaRequisitos.ParaActividad(_soldadura),
            "de un riesgo del contrato sin validar" => ConRiesgo(PlantillaRequisitos.ParaRiesgo(_altura), validado: false),
            _ => PlantillaRequisitos.ParaRiesgo(_altura),
        };
        var requisito = Requisito(plantilla);

        // Acceso total al Tenant: la plantilla es visible, lo que la deja fuera es que no alcanza al contrato.
        var resultado = await Marcar().Handle(Peticion(requisito), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(NoAplicaRequisitoErrores.RequisitoNoEncontrado.Codigo);
        NadaGuardado();
    }

    [Fact]
    public async Task Marcar_un_requisito_de_una_Actividad_anulada_responde_como_si_no_existiera()
    {
        // Una Actividad que aún no había empezado y se anuló no vale ningún día en el contrato.
        var actividad = ActividadContrato.Anadir(_contrato, _soldadura, _usuario, Hoy.AddDays(5), Hoy);
        actividad.Anular(_contrato, "No se hará", _usuario, Ahora.UtcDateTime);
        _contratosConsulta.ListaActividades.Add(actividad);
        var requisito = Requisito(PlantillaRequisitos.ParaActividad(_soldadura));

        var resultado = await Marcar().Handle(Peticion(requisito), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(NoAplicaRequisitoErrores.RequisitoNoEncontrado.Codigo);
        NadaGuardado();
    }

    [Fact]
    public async Task Marcar_un_requisito_de_una_Actividad_cerrada_con_ultimo_dia_se_admite()
    {
        var actividad = ActividadContrato.Anadir(_contrato.Id, _soldadura, _usuario);
        actividad.Cerrar(_contrato, Hoy.AddDays(3), "Acaba la obra", _usuario, Ahora.UtcDateTime);
        _contratosConsulta.ListaActividades.Add(actividad);
        var requisito = Requisito(PlantillaRequisitos.ParaActividad(_soldadura));

        var resultado = await Marcar().Handle(Peticion(requisito), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue(resultado.Error.Mensaje);
        _unitOfWork.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public async Task Marcar_un_requisito_de_una_Actividad_que_aun_no_ha_empezado_se_admite()
    {
        // A diferencia de la selección de capas de la aptitud, alcanzar al contrato no mira si la Actividad vale hoy.
        _contratosConsulta.ListaActividades.Add(ActividadContrato.Anadir(_contrato, _soldadura, _usuario, Hoy.AddDays(5), Hoy));
        var requisito = Requisito(PlantillaRequisitos.ParaActividad(_soldadura));

        var resultado = await Marcar().Handle(Peticion(requisito), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue(resultado.Error.Mensaje);
        _unitOfWork.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public async Task Marcar_un_requisito_de_otro_contrato_con_esa_Actividad_responde_como_si_no_existiera()
    {
        // La Actividad la tiene otro contrato del mismo Tenant, no este.
        var otro = ContratoAcceso.Crear(_cliente, _centro, Guid.NewGuid(), new DateOnly(2026, 1, 1), null, null);
        _contratosConsulta.ListaActividades.Add(ActividadContrato.Anadir(otro.Id, _soldadura, _usuario));
        var requisito = Requisito(PlantillaRequisitos.ParaActividad(_soldadura));

        var resultado = await Marcar().Handle(Peticion(requisito), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(NoAplicaRequisitoErrores.RequisitoNoEncontrado.Codigo);
        NadaGuardado();
    }

    [Theory]
    [InlineData("plantilla retirada")]
    [InlineData("requisito retirado")]
    public async Task Marcar_un_requisito_que_ya_no_esta_activo_responde_como_si_no_existiera(string caso)
    {
        var plantilla = PlantillaRequisitos.ParaCentro(_centro);
        var requisito = Requisito(plantilla);
        if (caso == "plantilla retirada")
            plantilla.Retirar();
        else
            plantilla.RetirarRequisito(requisito.Id);

        var resultado = await Marcar().Handle(Peticion(requisito), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(NoAplicaRequisitoErrores.RequisitoNoEncontrado.Codigo);
        NadaGuardado();
    }

    [Fact]
    public async Task Marcar_un_requisito_de_un_riesgo_Validado_de_otro_contrato_responde_como_si_no_existiera()
    {
        // El riesgo lo tiene Validado otro contrato del mismo Tenant, no este.
        var otro = ContratoAcceso.Crear(_cliente, _centro, Guid.NewGuid(), new DateOnly(2026, 1, 1), null, null);
        var riesgo = RiesgoContrato.Proponer(otro.Id, _altura, _usuario);
        riesgo.Validar(_usuario, Ahora.UtcDateTime);
        _contratosConsulta.ListaRiesgos.Add(riesgo);
        var requisito = Requisito(PlantillaRequisitos.ParaRiesgo(_altura));

        var resultado = await Marcar().Handle(Peticion(requisito), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(NoAplicaRequisitoErrores.RequisitoNoEncontrado.Codigo);
        NadaGuardado();
    }

    [Fact]
    public async Task Marcar_un_requisito_de_vehiculo_o_maquina_de_una_plantilla_que_alcanza_al_contrato_se_admite()
    {
        // B-16 admite el «No aplica» sobre un vehículo o máquina: Marcar no excluye esa Entidad, a diferencia de los ajustes.
        var plataforma = new TipoDocumento("Inspección periódica de la plataforma elevadora", 12, aplicaVencimientoAutomatico: true,
            orden: 2, AmbitoAplicacion.Vehiculo);
        var plantilla = PlantillaRequisitos.ParaCentro(_centro);
        var requisito = plantilla.AnadirRequisito(plataforma, new RequisitoBase("b16c-vehiculo", "Base vehículo", "Convenio", NivelExigencia.N2),
            new AtributosRequisito(
                OrigenRequisito.Convenio, ModoVigenciaRequisito.Fija, 12, null, true, null, DestinatarioRequisito.Todos,
                TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec));
        _plantillas.Plantillas.Add(plantilla);
        requisito.Entidad.Should().Be(EntidadRequisito.VehiculoOMaquina);
        var maquina = Guid.NewGuid();

        var resultado = await Marcar().Handle(Peticion(requisito) with { SujetoId = maquina }, CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue(resultado.Error.Mensaje);
        _plantillasConsulta.Excepciones.Should().ContainSingle().Which.SujetoId.Should().Be(maquina);
    }

    [Fact]
    public async Task Marcar_sin_el_Cliente_empresarial_del_contrato_en_cartera_responde_no_encontrado_sin_guardar()
    {
        var requisito = Requisito(ConActividad(PlantillaRequisitos.ParaActividad(_soldadura)));
        var fueraDeCartera = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [Guid.NewGuid()]);

        var resultado = await Marcar(fueraDeCartera).Handle(Peticion(requisito), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(ContratoAccesoErrores.NoEncontrado.Codigo);
        NadaGuardado();
    }

    // ── Apoyo ────────────────────────────────────────────────────────────────────────

    private PlantillaRequisitos ConActividad(PlantillaRequisitos plantilla)
    {
        _contratosConsulta.ListaActividades.Add(ActividadContrato.Anadir(_contrato.Id, _soldadura, _usuario));
        return plantilla;
    }

    private PlantillaRequisitos ConRiesgo(PlantillaRequisitos plantilla, bool validado)
    {
        var riesgo = RiesgoContrato.Proponer(_contrato.Id, _altura, _usuario);
        if (validado)
            riesgo.Validar(_usuario, Ahora.UtcDateTime);
        _contratosConsulta.ListaRiesgos.Add(riesgo);
        return plantilla;
    }

    // Un requisito N2 de convenio o, en la plantilla de exigencias del Cliente empresarial, una exigencia N3: los dos niveles
    // que admiten «No aplica».
    private RequisitoPlantilla Requisito(PlantillaRequisitos plantilla)
    {
        var exigencia = plantilla.Tipo == TipoPlantillaRequisitos.ExigenciasClienteEmpresarial;
        var requisito = plantilla.AnadirRequisito(
            _formacion,
            exigencia ? null : new RequisitoBase("b16c-convenio", "Base convenio", "Convenio", NivelExigencia.N2),
            new AtributosRequisito(
                exigencia ? OrigenRequisito.ExigenciaN3 : OrigenRequisito.Convenio, ModoVigenciaRequisito.Fija, 12, null, true, null,
                DestinatarioRequisito.Todos, TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec));
        _plantillas.Plantillas.Add(plantilla);
        return requisito;
    }

    private MarcarNoAplicaRequisitoCommandHandler Marcar(AlcanceDatosServiceFalso? alcance = null) =>
        new(_contratos, _excepciones, _plantillasConsulta, _contratosConsulta, _documentos, alcance ?? new AlcanceDatosServiceFalso(),
            new TransaccionDeComandoFalsa(), _unitOfWork, new CurrentUserServiceFalso(_usuario), new RelojFijo(Ahora),
            new AutorizacionInboundQuePermite());

    private MarcarNoAplicaRequisitoCommand Peticion(RequisitoPlantilla requisito) =>
        new(_contrato.Id, requisito.Id, null, "No subirá a la plataforma elevadora", "Ana Ruiz", "Directora de PRL", _respaldo.Id);

    private void NadaGuardado()
    {
        _plantillasConsulta.Excepciones.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    private sealed class ExcepcionesFalsas(List<ExcepcionRequisito> excepciones) : IExcepcionRequisitoRepository
    {
        public Task<ExcepcionRequisito?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult(excepciones.FirstOrDefault(e => e.Id == id));

        public void Agregar(ExcepcionRequisito excepcion) => excepciones.Add(excepcion);
    }

    private sealed class RelojFijo(DateTimeOffset ahora) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => ahora;
    }
}
