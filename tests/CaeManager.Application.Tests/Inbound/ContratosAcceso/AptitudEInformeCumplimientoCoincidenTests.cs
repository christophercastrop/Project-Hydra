using CaeManager.Application.BandejaSalida;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.Cumplimiento;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.ContratosAcceso.Informes;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Inbound.Requisitos;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Application.Tests.TiposDocumento;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.Cumplimiento;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

/// <summary>
/// La aptitud (<see cref="EvaluadorAptitudInbound"/>, la de «Aptos hoy» y la portería) y el informe de cumplimiento del Tenant TCE
/// cuentan lo mismo porque los dos usan <c>ValoradorRequisitoInbound</c>, que resuelve los requisitos por capas (B-15a y B-15b:
/// Actividades y riesgos Validados del contrato, país de la Empresa contratista y ajustes «Modificar» e «Incluir»). Cada caso
/// monta un escenario y comprueba, con los mismos datos, el estado del Trabajador, el recuento del informe y que el Trabajador es
/// Apto (o en tolerancia) si y solo si el informe no cuenta nada que no esté al día. Vale para un solo contrato: con varios
/// basta uno en regla para entrar y el informe sigue contando lo que falta en los demás. Precondición: el Trabajador tiene la
/// Asignación individual confirmada y vigente (la siembra <c>Dar</c>). Sin ella la aptitud no da fila y el informe, que
/// valora requisitos y no asignaciones, puede contarlo al día: ese caso queda fuera de esta propiedad.
/// Los datos son ficticios.
/// </summary>
public class AptitudEInformeCumplimientoCoincidenTests
{
    // Miércoles 17/11/2026, 11:00 en Madrid (10:00 UTC).
    private static readonly DateTimeOffset Ahora = new(2026, 11, 17, 10, 0, 0, TimeSpan.Zero);

    private readonly Guid _cliente = Guid.NewGuid();
    private readonly Guid _tenantContratista = Guid.NewGuid();
    private readonly Guid _usuario = Guid.NewGuid();
    private readonly ContratosAccesoQueryContextFalso _contratos = new();
    private readonly TiposDocumentoQueryContextFalso _tipos = new();
    private readonly PlantillaRequisitosRepositorioFalso _plantillas = new();
    private readonly PlantillasRequisitosQueryContextFalso _plantillasConsulta;
    private readonly CentrosQueryContextFalso _centros = new();
    private readonly EmpresasQueryContextFalso _empresas = new();
    private readonly List<EvidenciaInbound> _evidencias = [];
    private readonly Centro _centro;
    private readonly ContratoAcceso _contrato;
    private readonly TipoDocumento _formacion;
    private readonly PlantillaRequisitos _delCentro;
    private readonly RequisitoPlantilla _formacionDelCentro;
    private readonly Guid _pilar = Guid.NewGuid();

    public AptitudEInformeCumplimientoCoincidenTests()
    {
        _plantillasConsulta = new PlantillasRequisitosQueryContextFalso(_plantillas);
        _centro = new Centro(_cliente, Guid.NewGuid(), "Planta Delta Norte");
        _centros.ListaCentros.Add(_centro);
        var montajes = new Empresa("Montajes Moncayo S.L.");
        _empresas.ListaEmpresas.Add(montajes);
        _contrato = ContratoAcceso.Crear(_cliente, _centro.Id, montajes.Id, new DateOnly(2026, 1, 1), null, null);
        _contrato.VincularTenantContratista(_tenantContratista);
        _contratos.ListaContratos.Add(_contrato);

        _formacion = Tipo("Carné de operador de plataforma elevadora", GrupoTipoDocumento.HabilitacionesYOficios,
            SensibilidadDocumental.DatosPersonales);
        // El Centro pide la formación con 12 meses de vigencia y 15 días de tolerancia.
        _delCentro = PlantillaRequisitos.ParaCentro(_centro.Id);
        _formacionDelCentro = Requisito(_delCentro, _formacion, 12, tolerancia: 15);
        _plantillas.Plantillas.Add(_delCentro);
    }

    [Theory]
    [InlineData(17, null, null, EstadoAptitudInbound.Apto)]
    [InlineData(2, null, null, EstadoAptitudInbound.EnTolerancia)]
    [InlineData(1, null, null, EstadoAptitudInbound.NoApto)]
    [InlineData(16, 0, 15, EstadoAptitudInbound.NoApto)]
    [InlineData(16, null, 0, EstadoAptitudInbound.NoApto)]
    [InlineData(16, 1, 15, EstadoAptitudInbound.EnTolerancia)]
    public async Task Con_asignacion_confirmada_el_cumplimiento_materializado_coincide_con_la_aptitud_al_vencer_el_requisito(
        int diaDeNoviembre, int? ajusteDelCentro, int? toleranciaClienteEmpresarial, EstadoAptitudInbound esperado)
    {
        if (ajusteDelCentro is not null)
            Modificar(_formacionDelCentro, _formacion, new ValoresModificadosRequisito(null, null, ajusteDelCentro, null));
        if (toleranciaClienteEmpresarial is not null)
        {
            var exigencias = PlantillaRequisitos.ParaExigenciasDe(_cliente);
            Requisito(exigencias, _formacion, 12, tolerancia: toleranciaClienteEmpresarial);
            _plantillas.Plantillas.Add(exigencias);
        }

        var vencimiento = new DateOnly(2026, 11, diaDeNoviembre);
        Dar(_formacion, vencimiento.AddYears(-1));

        var fila = await ComprobarQueCoinciden(esperado, "cada nivel aplica su tolerancia al mismo vencimiento y manda el menos favorable");
        var contexto = new CumplimientoEnMemoria();
        var suscriptor = new SuscriptorCumplimientoInbound(contexto, contexto, _contratos,
            new EvidenciasQueryContextFalso(_evidencias), _plantillasConsulta, _tipos, new RelojFijo(Ahora));
        await suscriptor.ProcesarAsync(new EventoBandejaSalidaLeido(
            Guid.NewGuid(), RecalcularCumplimientoInbound.TipoEstable, 1, _contrato.Id, "{}", Ahora.UtcDateTime), CancellationToken.None);

        var estado = contexto.Estados.Should().ContainSingle().Which;
        estado.ContratoAccesoId.Should().Be(fila.ContratoAccesoId);
        estado.ParticipacionId.Should().Be(_contrato.Participaciones.Single().Id);
        estado.TrabajadorOrigenId.Should().Be(fila.TrabajadorId);
        estado.TipoDocumentoId.Should().Be(_formacion.Id);
        estado.Estado.Should().Be(fila.Estado.ToString());
        if (esperado == EstadoAptitudInbound.NoApto)
            fila.Causa.Should().Be(CausaNoAptitudInbound.Vencido);
        else
            fila.Causa.Should().BeNull();
        estado.Causa.Should().Be(fila.Causa?.ToString());
        fila.FechaVencimiento.Should().Be(vencimiento);
        estado.Vencimiento.Should().Be(vencimiento);
    }

    [Theory]
    [InlineData(false, EstadoAptitudInbound.Apto)]
    [InlineData(true, EstadoAptitudInbound.NoApto)]
    public async Task Un_Apto_posterior_levanta_el_No_apto_en_el_cumplimiento_y_solo_acredita_en_su_contrato(
        bool enOtroContrato, EstadoAptitudInbound esperado)
    {
        var aptitud = Tipo("Certificado de aptitud médica", GrupoTipoDocumento.VigilanciaDeLaSalud, SensibilidadDocumental.CategoriaEspecialSalud);
        aptitud.EstablecerSoloConclusionAptitud(true);
        Requisito(_delCentro, aptitud, 12);
        var otro = ContratoAcceso.Crear(_cliente, _centro.Id, _contrato.EmpresaContratistaId, new DateOnly(2026, 2, 1), null, null);
        otro.VincularTenantContratista(_tenantContratista);
        otro.Suspender();
        _contratos.ListaContratos.Add(otro);
        Dar(_formacion, new DateOnly(2026, 6, 1));
        Dar(aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.NoApto);
        await Comprobar(EstadoAptitudInbound.NoApto);

        Dar(aptitud, new DateOnly(2026, 9, 2), ConclusionAptitud.Apto, contrato: enOtroContrato ? otro : null);
        await Comprobar(esperado);

        async Task Comprobar(EstadoAptitudInbound estado)
        {
            var (evaluacion, informe) = await EvaluarYInformar();
            evaluacion.Trabajadores.Should().ContainSingle().Which.Dto.Estado.Should().Be(estado);
            informe.Total.RequisitosTrabajadorNoAlDia.Should().Be(estado == EstadoAptitudInbound.Apto ? 0 : 1);
            var contexto = new CumplimientoEnMemoria();
            await new SuscriptorCumplimientoInbound(contexto, contexto, _contratos, new EvidenciasQueryContextFalso(_evidencias),
                _plantillasConsulta, _tipos, new RelojFijo(Ahora)).ProcesarAsync(new EventoBandejaSalidaLeido(
                    Guid.NewGuid(), RecalcularCumplimientoInbound.TipoEstable, 1, _contrato.Id, "{}", Ahora.UtcDateTime), CancellationToken.None);
            contexto.Estados.Single(e => e.TipoDocumentoId == aptitud.Id).Estado.Should().Be(estado.ToString());
        }
    }

    [Theory]
    [InlineData(TratamientoRequisitosReingreso.Conservar, EstadoAptitudInbound.Apto, 1)]
    [InlineData(TratamientoRequisitosReingreso.Rechazar, EstadoAptitudInbound.NoApto, 1)]
    [InlineData(TratamientoRequisitosReingreso.Limpiar, EstadoAptitudInbound.NoApto, 1)]
    [InlineData(TratamientoRequisitosReingreso.Rechazar, EstadoAptitudInbound.NoApto, 2)]
    [InlineData(TratamientoRequisitosReingreso.Limpiar, EstadoAptitudInbound.NoApto, 2)]
    [InlineData(TratamientoRequisitosReingreso.Rechazar, EstadoAptitudInbound.NoApto, 3)]
    public async Task La_aptitud_y_el_informe_cortan_por_subida_y_conservan_el_bloqueo_medico(
        TratamientoRequisitosReingreso tratamiento, EstadoAptitudInbound antesDeOtraSubida, int reincorporaciones)
    {
        var hoy = new DateOnly(2026, 11, 17);
        var ultima = Ahora.UtcDateTime.AddHours(-1);
        var corte = reincorporaciones == 1 ? ultima : ultima.AddDays(-2);
        _contrato.AnadirParticipacion(Guid.NewGuid(), hoy.AddDays(-6));
        void Volver(TratamientoRequisitosReingreso eleccion, DateTime instante)
        {
            var alta = DateOnly.FromDateTime(instante);
            _contrato.RetirarParticipacion(_contrato.EmpresaContratistaId, alta.AddDays(-1), _usuario, instante.AddDays(-1));
            _contrato.AnadirParticipacion(_contrato.EmpresaContratistaId, alta, eleccion, _usuario, instante);
        }

        if (reincorporaciones == 3)
            Volver(TratamientoRequisitosReingreso.Conservar, corte.AddDays(-2));
        Volver(tratamiento, corte);
        if (reincorporaciones > 1)
            Volver(TratamientoRequisitosReingreso.Conservar, ultima);

        Dar(_formacion, hoy); // La versión anterior no escribió la fecha de subida.
        await ComprobarQueCoinciden(antesDeOtraSubida, "una validación sin fecha de subida no supera el corte");
        Dar(_formacion, hoy, subida: corte.AddDays(-2));
        var fila = await ComprobarQueCoinciden(antesDeOtraSubida, "validar después un documento de la cola anterior no cambia su subida");
        fila.Causa.Should().Be(tratamiento switch
        {
            TratamientoRequisitosReingreso.Rechazar => CausaNoAptitudInbound.Rechazado,
            TratamientoRequisitosReingreso.Limpiar => CausaNoAptitudInbound.PendienteDeSubir,
            _ => null,
        });
        Dar(_formacion, hoy, subida: corte.AddMinutes(1));
        await ComprobarQueCoinciden(EstadoAptitudInbound.Apto, "se subió y se validó después");

        var aptitud = Tipo("Certificado de aptitud médica", GrupoTipoDocumento.VigilanciaDeLaSalud, SensibilidadDocumental.CategoriaEspecialSalud);
        aptitud.EstablecerSoloConclusionAptitud(true);
        _plantillasConsulta.Equivalencias.Add(EquivalenciaDocumental.Crear(aptitud, _formacionDelCentro));
        // Con dos reincorporaciones, el corte es heredado y el «No apto» lo registró la versión anterior.
        Dar(aptitud, hoy.AddMonths(-1), ConclusionAptitud.NoApto, reincorporaciones == 2 ? null : corte.AddDays(-2));
        await ComprobarQueCoinciden(EstadoAptitudInbound.NoApto, "un «No apto» vigente anterior sigue bloqueando");
    }

    [Theory]
    [InlineData("2026-06-01", EstadoAptitudInbound.Apto, "vigente para los dos niveles")]
    [InlineData("2025-11-10", EstadoAptitudInbound.NoApto, "en tolerancia para el Centro y vencida para el Cliente: manda el peor")]
    public async Task Con_capas_el_mismo_tipo_del_Centro_y_del_Cliente_da_el_mismo_veredicto_en_la_aptitud_y_en_el_informe(
        string emision, EstadoAptitudInbound esperado, string porQue)
    {
        // El Cliente empresarial pide la misma formación con 6 meses: un solo requisito con dos niveles («Cubre N niveles»).
        var exigencias = PlantillaRequisitos.ParaExigenciasDe(_cliente);
        Requisito(exigencias, _formacion, 6);
        _plantillas.Plantillas.Add(exigencias);
        Dar(_formacion, DateOnly.Parse(emision, System.Globalization.CultureInfo.InvariantCulture));

        await ComprobarQueCoinciden(esperado, porQue);
    }

    [Theory]
    [InlineData(true, EstadoAptitudInbound.Apto)]
    [InlineData(false, EstadoAptitudInbound.NoApto)]
    public async Task Con_No_aplica_vigente_el_requisito_no_bloquea_la_aptitud_y_el_informe_lo_cuenta_al_dia(
        bool conNoAplica, EstadoAptitudInbound esperado)
    {
        // La formación venció hace meses: sin «No aplica» deja al Trabajador No apto y no está al día.
        Dar(_formacion, new DateOnly(2025, 6, 1));
        if (conNoAplica)
            NoAplica(_formacionDelCentro, _pilar);

        await ComprobarQueCoinciden(esperado, conNoAplica ? "«No aplica» cuenta como cumplido (DECISION_LOG 2026-11-26)" : "control");
    }

    [Fact]
    public async Task Con_No_aplica_solo_en_el_nivel_del_Centro_manda_el_nivel_del_Cliente_en_la_aptitud_y_en_el_informe()
    {
        var exigencias = PlantillaRequisitos.ParaExigenciasDe(_cliente);
        Requisito(exigencias, _formacion, 6);
        _plantillas.Plantillas.Add(exigencias);
        // Vigente para el Centro (12 meses) y vencida para el Cliente (6 meses); el «No aplica» quita solo el nivel del Centro.
        Dar(_formacion, new DateOnly(2026, 3, 1));
        NoAplica(_formacionDelCentro, _pilar);

        await ComprobarQueCoinciden(EstadoAptitudInbound.NoApto, "el nivel del Cliente sigue exigido y está vencido");
    }

    [Theory]
    [InlineData("2026-06-01", EstadoAptitudInbound.Apto)]
    [InlineData("2025-11-10", EstadoAptitudInbound.NoApto)]
    public async Task Con_una_evidencia_de_un_tipo_equivalente_la_aptitud_y_el_informe_dan_el_mismo_veredicto(
        string emision, EstadoAptitudInbound esperado)
    {
        // El equivalente es de formación PRL, que no admite tolerancia (R-6 por el tipo que acredita): vencido hace 7 días, No apto.
        var cursoPrl = Tipo("Curso PRL 60 h", GrupoTipoDocumento.FormacionPrl, SensibilidadDocumental.DatosPersonales);
        _plantillasConsulta.Equivalencias.Add(EquivalenciaDocumental.Crear(cursoPrl, _formacionDelCentro));
        Dar(cursoPrl, DateOnly.Parse(emision, System.Globalization.CultureInfo.InvariantCulture));

        await ComprobarQueCoinciden(esperado, "la equivalencia cuenta igual en los dos");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Archivar_cualquiera_de_los_dos_tipos_impide_acreditar_por_equivalencia_en_aptitud_e_informe(
        bool archivarElQueCubre)
    {
        var curso = Tipo("Curso PRL 60 h", GrupoTipoDocumento.FormacionPrl, SensibilidadDocumental.DatosPersonales);
        var equivalencia = EquivalenciaDocumental.Crear(curso, _formacionDelCentro);
        _plantillasConsulta.Equivalencias.Add(equivalencia);
        Dar(curso, new DateOnly(2026, 6, 1));
        await ComprobarQueCoinciden(EstadoAptitudInbound.Apto, "el curso vigente acredita la formación");

        (archivarElQueCubre ? curso : _formacion).Archivar(sustituto: null);

        await ComprobarQueCoinciden(EstadoAptitudInbound.NoApto, "la formación sigue exigida y el curso ya no la acredita");
        equivalencia.Activa.Should().BeTrue("la valoración no retira la equivalencia");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_No_apto_vigente_del_equivalente_bloquea_tras_archivar_un_tipo_hasta_retirar_la_equivalencia(
        bool archivarElQueCubre)
    {
        var aptitud = Tipo("Certificado de aptitud médica", GrupoTipoDocumento.VigilanciaDeLaSalud, SensibilidadDocumental.CategoriaEspecialSalud);
        aptitud.EstablecerSoloConclusionAptitud(true);
        var equivalencia = EquivalenciaDocumental.Crear(aptitud, _formacionDelCentro);
        _plantillasConsulta.Equivalencias.Add(equivalencia);
        Dar(aptitud, new DateOnly(2026, 6, 1), ConclusionAptitud.NoApto);
        Dar(_formacion, new DateOnly(2026, 9, 1));
        await ComprobarQueCoinciden(EstadoAptitudInbound.NoApto, "el «No apto» vigente prevalece sobre la formación posterior");
        Dar(aptitud, new DateOnly(2026, 7, 1), ConclusionAptitud.Apto);
        await ComprobarQueCoinciden(EstadoAptitudInbound.Apto, "lo levanta un «Apto» posterior del mismo tipo");
        _evidencias.RemoveAt(_evidencias.Count - 1);

        (archivarElQueCubre ? aptitud : _formacion).Archivar(sustituto: null);
        await ComprobarQueCoinciden(EstadoAptitudInbound.NoApto, "archivar un tipo no levanta el bloqueo");

        equivalencia.Retirar();
        await ComprobarQueCoinciden(EstadoAptitudInbound.Apto, "retirada la equivalencia, basta la formación vigente");
    }

    [Fact]
    public async Task Un_No_apto_caducado_del_equivalente_archivado_no_quita_la_tolerancia_del_tipo_propio()
    {
        var aptitud = Tipo("Certificado de aptitud médica", GrupoTipoDocumento.VigilanciaDeLaSalud, SensibilidadDocumental.CategoriaEspecialSalud);
        aptitud.EstablecerSoloConclusionAptitud(true);
        _plantillasConsulta.Equivalencias.Add(EquivalenciaDocumental.Crear(aptitud, _formacionDelCentro));
        Dar(aptitud, new DateOnly(2025, 6, 1), ConclusionAptitud.NoApto);
        Dar(_formacion, new DateOnly(2025, 11, 10));
        aptitud.Archivar(sustituto: null);

        await ComprobarQueCoinciden(EstadoAptitudInbound.EnTolerancia, "la formación venció hace siete días y admite quince");
    }

    // ---------------------------------------------------------------- B-15b: resolución completa por capas

    [Theory]
    [InlineData(false, EstadoAptitudInbound.Apto)]
    [InlineData(true, EstadoAptitudInbound.NoApto)]
    public async Task Una_Actividad_del_contrato_suma_su_requisito_igual_en_la_aptitud_y_en_el_informe(
        bool conActividad, EstadoAptitudInbound esperado)
    {
        var actividad = new ActividadCatalogo("montaje-de-andamios", "Montaje de andamios");
        var plantilla = PlantillaRequisitos.ParaActividad(actividad);
        Requisito(plantilla, Tipo("Carné de montador de andamios", GrupoTipoDocumento.HabilitacionesYOficios,
            SensibilidadDocumental.DatosPersonales), 12);
        _plantillas.Plantillas.Add(plantilla);
        Dar(_formacion, new DateOnly(2026, 6, 1));
        if (conActividad)
            _contratos.ListaActividades.Add(ActividadContrato.Anadir(_contrato.Id, actividad, _usuario));

        await ComprobarQueCoinciden(esperado, "la Actividad del contrato pide el carné, que no tiene",
            new RecuentoCumplimientoInbound(0, 0, 1, conActividad ? 1 : 0));
    }

    [Fact]
    public async Task Una_Actividad_cerrada_antes_de_hoy_no_suma_ni_en_la_aptitud_ni_en_el_informe()
    {
        // B15b-5 L3: cerrada ayer (16/11/2026) con último día ayer; hoy es el 17/11/2026.
        var actividad = new ActividadCatalogo("montaje-de-andamios", "Montaje de andamios");
        var plantilla = PlantillaRequisitos.ParaActividad(actividad);
        Requisito(plantilla, Tipo("Carné de montador de andamios", GrupoTipoDocumento.HabilitacionesYOficios,
            SensibilidadDocumental.DatosPersonales), 12);
        _plantillas.Plantillas.Add(plantilla);
        Dar(_formacion, new DateOnly(2026, 6, 1));
        var cerrada = ActividadContrato.Anadir(_contrato.Id, actividad, _usuario);
        cerrada.Cerrar(_contrato, new DateOnly(2026, 11, 16), "Fin de los trabajos", _usuario,
            new DateTime(2026, 11, 16, 9, 0, 0, DateTimeKind.Utc));
        _contratos.ListaActividades.Add(cerrada);

        await ComprobarQueCoinciden(EstadoAptitudInbound.Apto, "la Actividad ya no vale en el contrato",
            new RecuentoCumplimientoInbound(0, 0, 1, 0));
    }

    [Theory]
    [InlineData(false, EstadoAptitudInbound.Apto)]
    [InlineData(true, EstadoAptitudInbound.NoApto)]
    public async Task Solo_un_riesgo_Validado_suma_su_requisito_igual_en_la_aptitud_y_en_el_informe(
        bool validado, EstadoAptitudInbound esperado)
    {
        var riesgo = RiesgoCatalogo.Nuevo("caida-en-altura", "Caída de personas a distinto nivel");
        var plantilla = PlantillaRequisitos.ParaRiesgo(riesgo);
        Requisito(plantilla, Tipo("Formación en uso de arnés", GrupoTipoDocumento.HabilitacionesYOficios,
            SensibilidadDocumental.DatosPersonales), 12);
        _plantillas.Plantillas.Add(plantilla);
        Dar(_formacion, new DateOnly(2026, 6, 1));
        var delContrato = RiesgoContrato.Proponer(_contrato.Id, riesgo, _usuario);
        if (validado)
            delContrato.Validar(_usuario, Ahora.UtcDateTime);
        _contratos.ListaRiesgos.Add(delContrato);

        await ComprobarQueCoinciden(esperado, "un riesgo propuesto no suma (CA-4) y uno Validado sí",
            new RecuentoCumplimientoInbound(0, 0, 1, validado ? 1 : 0));
    }

    [Theory]
    [InlineData("ES", EstadoAptitudInbound.Apto)]
    [InlineData("PT", EstadoAptitudInbound.NoApto)]
    [InlineData(null, EstadoAptitudInbound.NoApto)]
    public async Task Un_requisito_de_Empresa_para_extranjeras_se_lee_con_el_pais_del_contrato_igual_en_la_aptitud_y_en_el_informe(
        string? pais, EstadoAptitudInbound esperado)
    {
        // El certificado A1 solo se pide a una Empresa contratista extranjera; sin país se pide todo (decisión 3 del 2026-12-03).
        var a1 = Tipo("Certificado A1", GrupoTipoDocumento.HabilitacionesYOficios, SensibilidadDocumental.DatosPersonales,
            AmbitoAplicacion.Empresa);
        Requisito(_delCentro, a1, 12, destinatario: DestinatarioRequisito.Extranjeros);
        _contrato.FijarPaisEmpresaContratista(pais);
        Dar(_formacion, new DateOnly(2026, 6, 1));

        var pide = esperado == EstadoAptitudInbound.NoApto;
        await ComprobarQueCoinciden(esperado, "el A1 se pide o no con el país, y la Empresa contratista no lo tiene",
            new RecuentoCumplimientoInbound(0, pide ? 1 : 0, 1, 0));
    }

    [Theory]
    [InlineData(false, EstadoAptitudInbound.Apto)]
    [InlineData(true, EstadoAptitudInbound.NoApto)]
    public async Task Un_Modificar_que_acorta_la_vigencia_de_su_nivel_da_el_mismo_veredicto_en_la_aptitud_y_en_el_informe(
        bool conAjuste, EstadoAptitudInbound esperado)
    {
        // Emitida el 01/06/2026: con los 12 meses del Centro vale; con 3 meses y sin tolerancia, venció el 01/09/2026.
        Dar(_formacion, new DateOnly(2026, 6, 1));
        if (conAjuste)
            Modificar(_formacionDelCentro, _formacion, new ValoresModificadosRequisito(ModoVigenciaRequisito.Fija, 3, 0, null));

        await ComprobarQueCoinciden(esperado, "el «Modificar» sustituye los valores de su nivel (decisión 2)",
            new RecuentoCumplimientoInbound(0, 0, conAjuste ? 0 : 1, conAjuste ? 1 : 0));
    }

    [Fact]
    public async Task Un_Modificar_que_quita_el_bloqueo_saca_el_requisito_de_la_aptitud_y_del_informe()
    {
        Dar(_formacion, new DateOnly(2025, 6, 1)); // vencida: sin el ajuste, No apto
        Modificar(_formacionDelCentro, _formacion, new ValoresModificadosRequisito(null, null, null, false));

        await ComprobarQueCoinciden(EstadoAptitudInbound.Apto, "en este contrato la formación ya no bloquea, y lo que no bloquea no cuenta",
            RecuentoCumplimientoInbound.Cero);
    }

    [Theory]
    [InlineData(false, EstadoAptitudInbound.Apto)]
    [InlineData(true, EstadoAptitudInbound.NoApto)]
    public async Task Un_Modificar_que_hace_bloquear_un_requisito_opcional_lo_cuenta_en_la_aptitud_y_en_el_informe(
        bool conAjuste, EstadoAptitudInbound esperado)
    {
        var epi = Tipo("Entrega de EPI", GrupoTipoDocumento.HabilitacionesYOficios, SensibilidadDocumental.DatosPersonales);
        var opcional = Requisito(_delCentro, epi, 12, bloquea: false);
        Dar(_formacion, new DateOnly(2026, 6, 1));
        if (conAjuste)
            Modificar(opcional, epi, new ValoresModificadosRequisito(null, null, null, true));

        await ComprobarQueCoinciden(esperado, "con el ajuste, la entrega de EPI bloquea en este contrato y falta",
            new RecuentoCumplimientoInbound(0, 0, 1, conAjuste ? 1 : 0));
    }

    [Fact]
    public async Task Un_Modificar_sobre_un_N1_no_relaja_ni_en_la_aptitud_ni_en_el_informe()
    {
        // El ajuste (24 meses, 30 días, no bloquea) se guardó antes de que el requisito subiera a N1: en un N1 solo endurece
        // (decisión 1 del 2026-12-03). Emitida el 01/10/2025: con 12 meses y 15 días de tolerancia venció; con 24, valdría.
        Modificar(_formacionDelCentro, _formacion, new ValoresModificadosRequisito(ModoVigenciaRequisito.Fija, 24, 30, false));
        typeof(RequisitoPlantilla).GetProperty(nameof(RequisitoPlantilla.NivelOrigen))!.SetValue(_formacionDelCentro, NivelExigencia.N1);
        Dar(_formacion, new DateOnly(2025, 10, 1));

        await ComprobarQueCoinciden(EstadoAptitudInbound.NoApto, "lo que relaja un N1 se ignora en los dos",
            new RecuentoCumplimientoInbound(0, 0, 0, 1));
    }

    [Fact]
    public async Task Un_Modificar_que_endurece_un_N1_valora_la_evidencia_con_la_vigencia_que_peor_la_deja_en_la_aptitud_y_en_el_informe()
    {
        // En un N1 el «Modificar» que acorta la vigencia a 6 meses se suma a los 12 del requisito (decisión 1 del 2026-12-03) y
        // cada evidencia se valora con la que peor la deja. Emitida el 01/04/2026: con 12 meses vale hasta el 01/04/2027; con 6,
        // venció el 01/10/2026 y ni con los 15 días de tolerancia llega a hoy (17/11/2026).
        typeof(RequisitoPlantilla).GetProperty(nameof(RequisitoPlantilla.NivelOrigen))!.SetValue(_formacionDelCentro, NivelExigencia.N1);
        Modificar(_formacionDelCentro, _formacion, new ValoresModificadosRequisito(ModoVigenciaRequisito.Fija, 6, 0, null));
        Dar(_formacion, new DateOnly(2026, 4, 1));

        var fila = await ComprobarQueCoinciden(EstadoAptitudInbound.NoApto, "manda la vigencia de 6 meses, que es la que peor la deja",
            new RecuentoCumplimientoInbound(0, 0, 0, 1));

        fila.Causa.Should().Be(CausaNoAptitudInbound.Vencido, "con la vigencia de 6 meses la formación está vencida");
        fila.FechaVencimiento.Should().Be(new DateOnly(2026, 10, 1), "el vencimiento es la emisión más los 6 meses del ajuste");
    }

    [Theory]
    [InlineData(false, EstadoAptitudInbound.Apto)]
    [InlineData(true, EstadoAptitudInbound.NoApto)]
    public async Task Un_Incluir_vigente_suma_su_nivel_igual_en_la_aptitud_y_en_el_informe(bool conInclusion, EstadoAptitudInbound esperado)
    {
        var epi = Tipo("Entrega de EPI", GrupoTipoDocumento.HabilitacionesYOficios, SensibilidadDocumental.DatosPersonales);
        Dar(_formacion, new DateOnly(2026, 6, 1));
        if (conInclusion)
        {
            _plantillasConsulta.Ajustes.Add(AjusteRequisitoContrato.Incluir(
                _contrato.Id, epi, new AtributosInclusionRequisito(ModoVigenciaRequisito.SinVencimiento, null, null, true, TiposContratacion.Todos, false, null, AmbitoDocumentoRequisito.GeneralTec),
                "Lo pide la dirección de la obra", _usuario, new DateOnly(2026, 11, 1), null, new DateOnly(2026, 11, 1)));
        }

        await ComprobarQueCoinciden(esperado, "el «Incluir» añade un nivel N3 que falta",
            new RecuentoCumplimientoInbound(0, 0, 1, conInclusion ? 1 : 0));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Un_No_aplica_sobre_un_nivel_que_solo_bloquea_por_su_Modificar_cuenta_al_dia_en_el_informe_y_no_bloquea(bool conAjuste)
    {
        // Un requisito opcional no cuenta en el informe; con un «Modificar» que lo hace bloquear, sí, y su «No aplica» lo deja al
        // día (DECISION_LOG 2026-11-26), como en la aptitud, que no lo exige.
        var epi = Tipo("Entrega de EPI", GrupoTipoDocumento.HabilitacionesYOficios, SensibilidadDocumental.DatosPersonales);
        var opcional = Requisito(_delCentro, epi, 12, bloquea: false);
        Dar(_formacion, new DateOnly(2026, 6, 1));
        if (conAjuste)
            Modificar(opcional, epi, new ValoresModificadosRequisito(null, null, null, true));
        NoAplica(opcional, _pilar);

        await ComprobarQueCoinciden(EstadoAptitudInbound.Apto, "el «No aplica» quita el nivel aunque tenga un «Modificar»",
            new RecuentoCumplimientoInbound(0, 0, conAjuste ? 2 : 1, 0));
    }

    [Fact]
    public async Task Un_No_aplica_en_el_unico_nivel_que_bloquea_cuenta_al_dia_aunque_quede_otro_nivel_que_no_bloquea()
    {
        // El Cliente empresarial pide la misma formación sin bloquear; el «No aplica» quita el nivel del Centro, que bloquea.
        var exigencias = PlantillaRequisitos.ParaExigenciasDe(_cliente);
        Requisito(exigencias, _formacion, 6, bloquea: false);
        _plantillas.Plantillas.Add(exigencias);
        Dar(_formacion, new DateOnly(2025, 6, 1));
        NoAplica(_formacionDelCentro, _pilar);

        await ComprobarQueCoinciden(EstadoAptitudInbound.Apto, "lo que queda no bloquea y el «No aplica» cuenta como cumplido",
            new RecuentoCumplimientoInbound(0, 0, 1, 0));
    }

    /// <summary>
    /// Con los mismos datos, el estado del Trabajador en la aptitud es el esperado y el informe cuenta su único requisito al día
    /// si y solo si la aptitud no lo deja No apto.
    /// </summary>
    private Task<AptoHoyDto> ComprobarQueCoinciden(EstadoAptitudInbound esperado, string porQue)
    {
        var alDia = esperado != EstadoAptitudInbound.NoApto;
        return ComprobarQueCoinciden(esperado, porQue, new RecuentoCumplimientoInbound(0, 0, alDia ? 1 : 0, alDia ? 0 : 1));
    }

    /// <summary>
    /// Cada eslabón es la conclusión y su estado («+» Aceptada, «-» Rechazada) y corrige al anterior. Todos llevan la misma hora de
    /// validación y de rechazo: el orden lo da la cadena. El certificado es del Centro y lo piden la aptitud, el informe y el
    /// cumplimiento por requisito.
    /// </summary>
    [Theory]
    [InlineData("NoApto+", EstadoAptitudInbound.NoApto)]
    [InlineData("NoApto-", EstadoAptitudInbound.NoApto)]
    [InlineData("NoApto- Apto+", EstadoAptitudInbound.Apto)]
    [InlineData("NoApto- AptoConRestricciones+", EstadoAptitudInbound.Apto)]
    [InlineData("NoApto- NoApto+", EstadoAptitudInbound.NoApto)]
    [InlineData("NoApto- Apto-", EstadoAptitudInbound.NoApto)]
    [InlineData("NoApto- Apto- Apto+", EstadoAptitudInbound.Apto)]
    [InlineData("NoApto- Apto- NoApto+", EstadoAptitudInbound.NoApto)]
    [InlineData("NoApto- Apto- NoApto- Apto+", EstadoAptitudInbound.Apto)]
    [InlineData("NoApto- Apto- NoApto- Apto-", EstadoAptitudInbound.NoApto)]
    [InlineData("Apto- NoApto- Apto+", EstadoAptitudInbound.Apto)]
    [InlineData("Apto- NoApto-", EstadoAptitudInbound.NoApto)]
    [InlineData("NoApto- (falta) Apto+", EstadoAptitudInbound.NoApto)]
    [InlineData("NoApto- Apto- (vuelve al primero)", EstadoAptitudInbound.NoApto)]
    [InlineData("NoApto- Apto+ (dos veces)", EstadoAptitudInbound.NoApto)]
    [InlineData("NoApto- Apto+ (dos más)", EstadoAptitudInbound.NoApto)]
    public async Task Decide_la_ultima_correccion_de_la_cadena(string cadena, EstadoAptitudInbound esperado)
    {
        var aptitud = Tipo("Certificado de aptitud médica", GrupoTipoDocumento.VigilanciaDeLaSalud, SensibilidadDocumental.CategoriaEspecialSalud);
        aptitud.EstablecerSoloConclusionAptitud(true);
        Requisito(_delCentro, aptitud, 12);
        Dar(_formacion, new DateOnly(2026, 9, 1));
        // Un «Apto» anterior al «No apto»: si este dejara de contar al rechazarlo, la persona entraría.
        Dar(aptitud, new DateOnly(2026, 6, 1), ConclusionAptitud.Apto);
        EvidenciaInbound? corregida = null, primera = null;
        var eslabones = cadena.Split(' ').Where(e => e[^1] is '+' or '-').ToList();
        foreach (var eslabon in eslabones)
        {
            Dar(aptitud, new DateOnly(2026, 7, 1), Enum.Parse<ConclusionAptitud>(eslabon[..^1]));
            var evidencia = _evidencias.Last();
            if (corregida is not null)
                evidencia.QueCorrigeA(cadena.Contains("(falta)", StringComparison.Ordinal) ? Guid.NewGuid() : corregida.Id);
            if (eslabon[^1] == '-')
                evidencia.Rechazar(CausaRechazoEvidenciaInbound.DatosErroneos, "No corresponde", _usuario, Ahora.UtcDateTime);
            primera ??= evidencia;
            corregida = evidencia;
        }

        if (cadena.Contains("(vuelve al primero)", StringComparison.Ordinal))
            primera!.QueCorrigeA(corregida!.Id);
        if (cadena.Contains("(dos veces)", StringComparison.Ordinal))
        {
            Dar(aptitud, new DateOnly(2026, 7, 1), ConclusionAptitud.Apto);
            _evidencias.Last().QueCorrigeA(primera!.Id);
        }
        for (var i = 0; i < 2 && cadena.Contains("(dos más)", StringComparison.Ordinal); i++)
        {
            Dar(aptitud, new DateOnly(2026, 7, 1), ConclusionAptitud.Apto);
            _evidencias.Last().QueCorrigeA(corregida!.Id);
        }

        foreach (var orden in new[] { false, true })
        {
            if (orden)
                _evidencias.Reverse();
            var entra = esperado == EstadoAptitudInbound.Apto;
            await ComprobarQueCoinciden(esperado, cadena, new RecuentoCumplimientoInbound(0, 0, entra ? 2 : 1, entra ? 0 : 1));
            (await CumplimientoDe(aptitud)).Should().Be(esperado.ToString());
        }
    }

    private async Task<string?> CumplimientoDe(TipoDocumento tipo)
    {
        var contexto = new CumplimientoEnMemoria();
        await new SuscriptorCumplimientoInbound(contexto, contexto, _contratos, new EvidenciasQueryContextFalso(_evidencias),
            _plantillasConsulta, _tipos, new RelojFijo(Ahora)).ProcesarAsync(new EventoBandejaSalidaLeido(
                Guid.NewGuid(), RecalcularCumplimientoInbound.TipoEstable, 1, _contrato.Id, "{}", Ahora.UtcDateTime), CancellationToken.None);
        return contexto.Estados.Single(e => e.TipoDocumentoId == tipo.Id).Estado;
    }

    [Fact]
    public async Task Entrar_por_un_contrato_en_regla_no_oculta_en_el_informe_lo_que_falta_en_otro()
    {
        Dar(_formacion, new DateOnly(2026, 6, 1));
        var otro = ContratoAcceso.Crear(_cliente, _centro.Id, _contrato.EmpresaContratistaId, new DateOnly(2026, 2, 1), null, null);
        otro.VincularTenantContratista(_tenantContratista);
        _contratos.ListaContratos.Add(otro);
        Dar(_formacion, new DateOnly(2025, 6, 1), contrato: otro);

        var (evaluacion, informe) = await EvaluarYInformar();

        evaluacion.Trabajadores.Should().ContainSingle().Which.Dto.Estado.Should().Be(EstadoAptitudInbound.Apto);
        informe.Total.RequisitosTrabajadorNoAlDia.Should().Be(1);
    }

    /// <summary>
    /// Con los mismos datos, el estado del Trabajador en la aptitud es el esperado, el informe da el recuento esperado y los dos
    /// coinciden: el Trabajador es No apto si y solo si el informe cuenta algún requisito, suyo o de su Empresa, no al día.
    /// Devuelve la fila del Trabajador en la aptitud.
    /// </summary>
    private async Task<AptoHoyDto> ComprobarQueCoinciden(EstadoAptitudInbound esperado, string porQue, RecuentoCumplimientoInbound recuento)
    {
        var (evaluacion, informe) = await EvaluarYInformar();
        var fila = evaluacion.Trabajadores.Should().ContainSingle().Subject.Dto;
        var estado = fila.Estado;
        estado.Should().Be(esperado, porQue);
        informe.Total.Should().Be(recuento, "el informe cuenta los requisitos igual que la aptitud los valora");
        (informe.Total.RequisitosEmpresaNoAlDia + informe.Total.RequisitosTrabajadorNoAlDia > 0)
            .Should().Be(estado == EstadoAptitudInbound.NoApto, "No apto en la aptitud si y solo si algo no está al día en el informe");
        return fila;
    }

    private async Task<(EvaluacionAptitudCentro Evaluacion, InformeCumplimientoInboundDto Informe)> EvaluarYInformar()
    {
        using var reloj = DiaDeNegocio.FijarRelojEnEsteFlujo(new RelojFijo(Ahora));
        var evidencias = new EvidenciasQueryContextFalso(_evidencias);
        var evaluacion = await new EvaluadorAptitudInbound(_contratos, evidencias, _plantillasConsulta, _tipos, new AlcanceDatosServiceFalso())
            .EvaluarAsync(_centro.Id, null, CancellationToken.None);
        var informe = await new ObtenerInformeCumplimientoInboundQueryHandler(
                _contratos, evidencias, _plantillasConsulta, _tipos, _centros, _empresas, new AlcanceDatosServiceFalso(),
                new AutorizacionInboundQuePermite(), new UsuarioLecturaInboundFalso(), new MediatorFalso { Respuesta = true },
                new CaeManager.Application.Common.InvalidadorAlcanceInerte())
            .Handle(new ObtenerInformeCumplimientoInboundQuery(), CancellationToken.None)
            ?? throw new InvalidOperationException("Con línea Inbound vigente se esperaba un informe.");
        return (evaluacion, informe);
    }

    private TipoDocumento Tipo(
        string nombre, GrupoTipoDocumento grupo, SensibilidadDocumental sensibilidad, AmbitoAplicacion ambito = AmbitoAplicacion.Trabajador)
    {
        var tipo = new TipoDocumento(nombre, 12, aplicaVencimientoAutomatico: true, orden: 1, ambito, sensibilidad: sensibilidad);
        tipo.EstablecerGrupo(grupo);
        _tipos.ListaTiposDocumento.Add(tipo);
        return tipo;
    }

    private static RequisitoPlantilla Requisito(
        PlantillaRequisitos plantilla, TipoDocumento tipo, int meses, int? tolerancia = null, bool bloquea = true,
        DestinatarioRequisito destinatario = DestinatarioRequisito.Todos) =>
        plantilla.AnadirRequisito(tipo, requisitoBase: null, new AtributosRequisito(
            plantilla.Tipo == TipoPlantillaRequisitos.ExigenciasClienteEmpresarial ? OrigenRequisito.ExigenciaN3 : OrigenRequisito.PropioTenant,
            ModoVigenciaRequisito.Fija, meses, tolerancia, bloquea, null, destinatario, TiposContratacion.Todos, [],
            AmbitoDocumentoRequisito.GeneralTec)).AnadidoEl(new DateOnly(2025, 1, 1));

    private void Modificar(RequisitoPlantilla requisito, TipoDocumento tipo, ValoresModificadosRequisito valores) =>
        _plantillasConsulta.Ajustes.Add(AjusteRequisitoContrato.Modificar(
            _contrato.Id, requisito, tipo, valores, "Trabajos en altura", _usuario, new DateOnly(2026, 11, 1), null,
            new DateOnly(2026, 11, 1)));

    private void NoAplica(RequisitoPlantilla requisito, Guid sujeto) =>
        _plantillasConsulta.Excepciones.Add(ExcepcionRequisito.Marcar(
            _contrato.Id, requisito, sujeto, "No subirá a la plataforma elevadora", "Ana Ruiz", "Directora de PRL", Guid.NewGuid(),
            _usuario, new DateOnly(2026, 11, 1), null, new DateOnly(2026, 11, 1)));

    private void Dar(TipoDocumento tipo, DateOnly emision, ConclusionAptitud? conclusion = null, DateTime? subida = null,
        ContratoAcceso? contrato = null)
    {
        contrato ??= _contrato;
        _contratos.SembrarAsignacion(contrato, _tenantContratista, _pilar);
        _evidencias.Add(EvidenciaInbound.Registrar(
            new EvidenciaInbound.Procedencia(contrato.Id, _tenantContratista, Guid.NewGuid(), Guid.NewGuid()),
            tipo.Id, new EvidenciaInbound.Sujeto(_pilar, "Pilar Sanjuán Aznar", "12345678Z"),
            emision, null, soloConclusionAptitud: conclusion is not null, conclusion,
            new EvidenciaInbound.ArchivoCopiado($"{Guid.NewGuid():N}/copia.pdf", new string('a', 64)),
            _usuario, Ahora.UtcDateTime, subida));
    }

    private sealed class CumplimientoEnMemoria : IEstadoCumplimientoInboundContext, IEstadoCumplimientoInboundQueryContext
    {
        private readonly List<VigenciaCumplimientoInbound> _vigencias = [];
        private readonly List<CambioCumplimientoInbound> _cambios = [];
        public List<EstadoCumplimientoInbound> Estados { get; } = [];

        public IQueryable<VigenciaCumplimientoInbound> VigenciasCumplimientoInbound =>
            new TestAsyncQueryable<VigenciaCumplimientoInbound>(_vigencias.AsQueryable());
        public IQueryable<EstadoCumplimientoInbound> EstadosCumplimientoInbound =>
            new TestAsyncQueryable<EstadoCumplimientoInbound>(Estados.AsQueryable());
        public IQueryable<CambioCumplimientoInbound> CambiosCumplimientoInbound =>
            new TestAsyncQueryable<CambioCumplimientoInbound>(_cambios.AsQueryable());

        public Task<T> EnLecturaConfirmadaAsync<T>(Func<CancellationToken, Task<T>> lectura, CancellationToken ct) => lectura(ct);
        public Task EsperarRecalculoAsync(Guid contratoId) => Task.CompletedTask;
        public Task SerializarRecalculoAsync(Guid contratoId) => Task.CompletedTask;
        public void Agregar(VigenciaCumplimientoInbound vigencia) => _vigencias.Add(vigencia);
        public void Agregar(EstadoCumplimientoInbound estado) => Estados.Add(estado);
        public void Agregar(CambioCumplimientoInbound cambio) => _cambios.Add(cambio);
    }

    private sealed class EvidenciasQueryContextFalso(List<EvidenciaInbound> evidencias) : IEvidenciasInboundQueryContext
    {
        public IQueryable<EvidenciaInbound> EvidenciasInbound => new TestAsyncQueryable<EvidenciaInbound>(evidencias.AsQueryable());
    }

    private sealed class RelojFijo(DateTimeOffset ahora) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => ahora;
    }
}
