using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

/// <summary>
/// Validar o rechazar exige que el contrato pida hoy ese tipo a ese sujeto, en los dos Commands que crean la decisión. Qué
/// filas ve quien valida lo decide la base y se prueba en integración.
/// </summary>
public partial class EvidenciasInboundTests
{
    [Theory]
    [InlineData(AmbitoDocumentoRequisito.GeneralTec, AmbitoDocumentoRequisito.GeneralTec, true)]
    [InlineData(AmbitoDocumentoRequisito.GeneralTec, AmbitoDocumentoRequisito.EspecificoTce, false)]
    [InlineData(AmbitoDocumentoRequisito.GeneralTec, AmbitoDocumentoRequisito.EspecificoCentro, false)]
    [InlineData(AmbitoDocumentoRequisito.EspecificoTce, AmbitoDocumentoRequisito.GeneralTec, true)]
    [InlineData(AmbitoDocumentoRequisito.EspecificoTce, AmbitoDocumentoRequisito.EspecificoTce, true)]
    [InlineData(AmbitoDocumentoRequisito.EspecificoTce, AmbitoDocumentoRequisito.EspecificoCentro, false)]
    [InlineData(AmbitoDocumentoRequisito.EspecificoCentro, AmbitoDocumentoRequisito.GeneralTec, true)]
    [InlineData(AmbitoDocumentoRequisito.EspecificoCentro, AmbitoDocumentoRequisito.EspecificoTce, true)]
    [InlineData(AmbitoDocumentoRequisito.EspecificoCentro, AmbitoDocumentoRequisito.EspecificoCentro, true)]
    [InlineData((AmbitoDocumentoRequisito)0, AmbitoDocumentoRequisito.GeneralTec, false)]
    public async Task La_decision_nueva_respeta_el_ambito_mas_estrecho_incluso_si_otra_capa_admite_un_general(
        AmbitoDocumentoRequisito original, AmbitoDocumentoRequisito pedido, bool admite)
    {
        _lector.Documentos[0] = Documento(_documento, soloConclusion: false, deTrabajador: true) with { AmbitoOriginal = original };
        PedirEnElCentro(_tipoFormacion, PedirSinBloquear with { AmbitoDocumento = pedido });
        (await DecidirAsync(_tipoFormacion)).Should().Be(admite ? Admitido : NoSePide);
        if (!admite)
            _orden.Should().NotContain(["Archivo", "AbrirOriginal", "GuardarCopia", "SaveChanges"]);
    }

    private static readonly DateOnly DiaDeLosRelojes = new(2026, 10, 23);

    // Las exigencias del Cliente empresarial de todas las pruebas: piden los dos tipos que no son el certificado, sin bloquear.
    // Una prueba que decide ella qué se pide empieza por SinPedidosComunes.
    private readonly PlantillaRequisitos _pedidosComunes;
    private readonly List<ExcepcionRequisito> _excepciones = [];
    private readonly List<EquivalenciaDocumental> _equivalencias = [];

    private static readonly AtributosRequisito PedirSinBloquear = new(OrigenRequisito.PropioTenant,
        ModoVigenciaRequisito.LaPoneElDocumento, null, null, false, null, DestinatarioRequisito.Todos, TiposContratacion.Todos, [],
        AmbitoDocumentoRequisito.GeneralTec);

    private PlantillaRequisitos CrearPedidosComunes()
    {
        var plantilla = PlantillaRequisitos.ParaExigenciasDe(_cliente);
        var atributos = PedirSinBloquear with { Origen = OrigenRequisito.ExigenciaN3 };
        plantilla.AnadirRequisito(_tipoFormacion, null, atributos);
        plantilla.AnadirRequisito(_tipoEmpresa, null, atributos);
        _plantillas.Agregar(plantilla);
        return plantilla;
    }

    private void SinPedidosComunes() => _plantillas.Plantillas.Remove(_pedidosComunes);

    private Requisitos.PlantillasRequisitosQueryContextFalso PlantillasLeidas()
    {
        var contexto = new Requisitos.PlantillasRequisitosQueryContextFalso(_plantillas) { Ajustes = _ajustes };
        contexto.Excepciones.AddRange(_excepciones);
        contexto.Equivalencias.AddRange(_equivalencias);
        return contexto;
    }

    private RequisitoPlantilla PedirEnElCentro(TipoDocumento tipo, AtributosRequisito? atributos = null)
    {
        var plantilla = PlantillaRequisitos.ParaCentro(_centro.Id);
        var requisito = plantilla.AnadirRequisito(tipo, null, atributos ?? PedirSinBloquear);
        _plantillas.Agregar(plantilla);
        return requisito;
    }

    private async Task<(Error? Evidencia, Error? Veredicto)> DecidirAsync(TipoDocumento tipo, bool rechaza = false)
    {
        var rechazo = rechaza ? new RechazoInicialEvidenciaInbound(CausaRechazoEvidenciaInbound.Ilegible, "No se lee.") : null;
        var veredicto = await RegistrarVeredicto().Handle(
            ComandoVeredicto(rechazo) with { TipoDocumentoId = tipo.Id }, CancellationToken.None);
        _veredictos.Lista.Clear();
        var evidencia = await Registrar().Handle(Comando(tipo) with { Rechazo = rechazo }, CancellationToken.None);
        return (evidencia.EsExitoso ? null : evidencia.Error, veredicto.EsExitoso ? null : veredicto.Error);
    }

    private static readonly (Error?, Error?) Admitido = (null, null);
    private static readonly (Error?, Error?) NoSePide = (EvidenciaInboundErrores.TipoNoEncontrado, EvidenciaInboundErrores.TipoNoEncontrado);

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task Un_tipo_que_el_contrato_no_pide_ni_se_valida_ni_se_rechaza_y_no_se_abre_el_archivo(bool rechaza, bool deTrabajador)
    {
        _lector.Documentos[0] = Documento(_documento, soloConclusion: false, deTrabajador: deTrabajador);
        var tipo = deTrabajador ? _tipoFormacion : _tipoEmpresa;
        SinPedidosComunes();
        PedirEnElCentro(deTrabajador ? _tipoEmpresa : _tipoFormacion);

        (await DecidirAsync(tipo, rechaza)).Should().Be(NoSePide);

        _repositorio.Agregadas.Should().BeEmpty();
        _almacen.Guardados.Should().BeEmpty();
        _orden.Should().NotContain(["Archivo", "AbrirOriginal", "GuardarCopia", "SaveChanges"]);

        _plantillas.Plantillas.Add(_pedidosComunes);
        (await DecidirAsync(tipo, rechaza)).Should().Be(Admitido, "control: con el tipo pedido, la misma decisión se admite");
    }

    [Fact]
    public async Task Un_equivalente_activo_del_tipo_pedido_se_decide_y_uno_retirado_no()
    {
        SinPedidosComunes();
        var pedido = new TipoDocumento("Formación de acceso", 12, aplicaVencimientoAutomatico: true, orden: 9,
            AmbitoAplicacion.Trabajador, sensibilidad: SensibilidadDocumental.DatosPersonales);
        _tipos.ListaTiposDocumento.Add(pedido);
        var requisito = PedirEnElCentro(pedido);
        (await DecidirAsync(_tipoFormacion)).Should().Be(NoSePide, "control: sin la equivalencia, nadie pide ese tipo");

        var equivalencia = EquivalenciaDocumental.Crear(_tipoFormacion, requisito);
        _equivalencias.Add(equivalencia);
        (await DecidirAsync(_tipoFormacion)).Should().Be(Admitido);

        equivalencia.Retirar();
        _repositorio.Agregadas.Clear();
        (await DecidirAsync(_tipoFormacion)).Should().Be(NoSePide);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Un_No_aplica_individual_solo_quita_el_tipo_a_ese_Trabajador(bool esElDelOriginal)
    {
        SinPedidosComunes();
        var requisito = PedirEnElCentro(_tipoFormacion);
        var trabajador = esElDelOriginal ? _lector.Documentos[0].TrabajadorId : Guid.NewGuid();
        _excepciones.Add(ExcepcionRequisito.Marcar(_contrato.Id, requisito, trabajador, "No trabaja en altura", "Ana Pérez",
            "Coordinadora", Guid.NewGuid(), Guid.NewGuid(), DiaDeLosRelojes, null, DiaDeLosRelojes));

        (await DecidirAsync(_tipoFormacion)).Should().Be(esElDelOriginal ? NoSePide : Admitido);
    }

    [Fact]
    public async Task Un_requisito_incluido_en_el_contrato_cuenta_desde_su_primer_dia()
    {
        SinPedidosComunes();
        AjusteRequisitoContrato Incluir(DateOnly desde) => AjusteRequisitoContrato.Incluir(_contrato.Id, _tipoFormacion,
            new AtributosInclusionRequisito(ModoVigenciaRequisito.LaPoneElDocumento, null, null, false, TiposContratacion.Todos, false,
                null, AmbitoDocumentoRequisito.GeneralTec),
            "Lo pide la dirección de la obra", Guid.NewGuid(), desde, null, DiaDeLosRelojes);

        _ajustes.Add(Incluir(DiaDeLosRelojes.AddDays(1)));
        (await DecidirAsync(_tipoFormacion)).Should().Be(NoSePide);

        _ajustes.Add(Incluir(DiaDeLosRelojes));
        (await DecidirAsync(_tipoFormacion)).Should().Be(Admitido);
    }

    // Si hace falta pedirlo lo decide la base al entregarlo; aquí el lector falso lo entrega siempre.
    [Fact]
    public async Task Un_certificado_de_aptitud_que_la_base_entrega_se_valida()
    {
        SinPedidosComunes();
        _lector.Documentos[0] = _lector.Documentos[0] with { SoloConclusionAptitud = true };

        (await Registrar().Handle(Comando(_tipoAptitud, ConclusionAptitud.Apto), CancellationToken.None)).EsExitoso.Should().BeTrue();

        _repositorio.Agregadas.Should().ContainSingle().Which.SoloConclusionAptitud.Should().BeTrue();
    }

    [Fact]
    public async Task Un_veredicto_en_ventana_cuyo_tipo_deja_de_pedirse_no_crea_evidencia_y_se_descarta()
    {
        var veredicto = VeredictoEnVentana(Ahora.AddSeconds(-11));
        SinPedidosComunes();

        var resultado = await Materializar(Ahora).Handle(new MaterializarVeredictosInboundCommand(), CancellationToken.None);

        resultado.Valor.Should().Be(0);
        _repositorio.Agregadas.Should().BeEmpty();
        _almacen.Guardados.Should().BeEmpty();
        veredicto.Estado.Should().Be(EstadoVeredictoInbound.Descartado);
    }
}
