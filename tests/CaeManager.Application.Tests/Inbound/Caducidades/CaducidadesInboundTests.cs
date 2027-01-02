using CaeManager.Application.Inbound.Caducidades;
using CaeManager.Application.Inbound.ConfiguracionTenant;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.Cumplimiento;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.ContratosAcceso.Informes;
using CaeManager.Application.Tests.BandejaSalida;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Inbound.ContratosAcceso;
using CaeManager.Application.Tests.Inbound.Requisitos;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Application.Tests.TiposDocumento;
using CaeManager.Application.BandejaSalida;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.Configuracion;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.Cumplimiento;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.Caducidades;

/// <summary>
/// Regla de fechas y emisión idempotente de las caducidades de Inbound (IN-42). Qué está vigente lo decide
/// <c>ValoradorRequisitoInbound</c>, el mismo de los demás informes; aquí se prueban la frontera del día, los plazos de 30, 15 y
/// 7 días, el interruptor C-1 y que repetir la pasada no duplica. Los datos son ficticios.
/// </summary>
public class CaducidadesInboundTests
{
    // Sábado 05/12/2026.
    private static readonly DateOnly Hoy = new(2026, 12, 5);
    private static readonly DateTime AhoraUtc = new(2026, 12, 5, 8, 0, 0, DateTimeKind.Utc);

    private readonly Guid _tenantContratista = Guid.NewGuid();
    private readonly Guid _usuario = Guid.NewGuid();
    private readonly ContratosAccesoQueryContextFalso _contratos = new();
    private readonly TiposDocumentoQueryContextFalso _tipos = new();
    private readonly PlantillaRequisitosRepositorioFalso _plantillas = new();
    private readonly PlantillasRequisitosQueryContextFalso _plantillasConsulta;
    private readonly List<EvidenciaInbound> _evidencias = [];
    private readonly HashSet<Guid> _confirmadas = [];
    private readonly List<ConfiguracionInboundTenant> _configuraciones = [];
    private readonly BandejaSalidaFalsa _bandeja = new();
    private readonly UnitOfWorkFalso _unidad = new();
    private readonly ContratoAcceso _contrato;
    private readonly PlantillaRequisitos _plantilla;
    private readonly TipoDocumento _seguro;

    public CaducidadesInboundTests()
    {
        _plantillasConsulta = new PlantillasRequisitosQueryContextFalso(_plantillas);
        var cliente = Guid.NewGuid();
        var centro = Guid.NewGuid();
        _contrato = ContratoAcceso.Crear(cliente, centro, Guid.NewGuid(), new DateOnly(2026, 1, 1), null, null);
        _contrato.VincularTenantContratista(_tenantContratista);
        _contratos.ListaContratos.Add(_contrato);
        _seguro = Tipo("Seguro de responsabilidad civil", AmbitoAplicacion.Empresa, GrupoTipoDocumento.SegurosYMutua);
        _plantilla = PlantillaRequisitos.ParaCentro(centro);
        Requisito(_seguro, ModoVigenciaRequisito.LaPoneElDocumento, null);
        _plantillas.Plantillas.Add(_plantilla);
    }

    // ── Regla de fechas ─────────────────────────────────────────────────────────

    [Theory]
    [InlineData(30, OlaAvisoVencimientoInbound.Dias30)]
    [InlineData(29, OlaAvisoVencimientoInbound.Dias30)]
    [InlineData(16, OlaAvisoVencimientoInbound.Dias30)]
    [InlineData(15, OlaAvisoVencimientoInbound.Dias15)]
    [InlineData(14, OlaAvisoVencimientoInbound.Dias15)]
    [InlineData(8, OlaAvisoVencimientoInbound.Dias15)]
    [InlineData(7, OlaAvisoVencimientoInbound.Dias7)]
    [InlineData(6, OlaAvisoVencimientoInbound.Dias7)]
    [InlineData(1, OlaAvisoVencimientoInbound.Dias7)]
    public void Al_dia_y_con_el_vencimiento_a_30_dias_o_menos_toca_por_vencer_con_la_ola_mas_pequena_que_lo_cubre(
        int dias, OlaAvisoVencimientoInbound ola)
    {
        var caducidad = ReglaCaducidadInbound.Clasificar(
            EstadoAptitudInbound.Apto, null, Hoy.AddDays(dias), noAplica: false, loFijaOtroContrato: false, Hoy);

        caducidad.Should().Be(new CaducidadInbound(TipoCaducidadInbound.PorVencer, ola, EnTolerancia: false));
    }

    [Theory]
    [InlineData(100)]
    [InlineData(45)]
    [InlineData(31)]
    [InlineData(0)]
    public void Al_dia_a_mas_de_30_dias_no_toca_nada_y_el_dia_del_vencimiento_todavia_vale(int dias)
    {
        ReglaCaducidadInbound.Clasificar(
            EstadoAptitudInbound.Apto, null, Hoy.AddDays(dias), noAplica: false, loFijaOtroContrato: false, Hoy).Should().BeNull();
    }

    [Fact]
    public void El_dia_siguiente_al_vencimiento_toca_caducado_fuera_de_tolerancia()
    {
        ReglaCaducidadInbound.Clasificar(
                EstadoAptitudInbound.NoApto, CausaNoAptitudInbound.Vencido, Hoy.AddDays(-1), noAplica: false, loFijaOtroContrato: false, Hoy)
            .Should().Be(new CaducidadInbound(TipoCaducidadInbound.Caducado, null, EnTolerancia: false));
    }

    [Fact]
    public void Vencido_dentro_de_su_tolerancia_toca_caducado_marcado()
    {
        ReglaCaducidadInbound.Clasificar(
                EstadoAptitudInbound.EnTolerancia, null, Hoy.AddDays(-3), noAplica: false, loFijaOtroContrato: false, Hoy)
            .Should().Be(new CaducidadInbound(TipoCaducidadInbound.Caducado, null, EnTolerancia: true));
    }

    [Theory]
    [InlineData(CausaNoAptitudInbound.SinDocumentoValidado)]
    [InlineData(CausaNoAptitudInbound.SinFechaDeVencimiento)]
    [InlineData(CausaNoAptitudInbound.NoAcreditado)]
    public void Un_no_apto_por_otra_causa_que_el_vencimiento_no_caduca(CausaNoAptitudInbound causa)
    {
        ReglaCaducidadInbound.Clasificar(
            EstadoAptitudInbound.NoApto, causa, Hoy.AddDays(-10), noAplica: false, loFijaOtroContrato: false, Hoy).Should().BeNull();
    }

    [Fact]
    public void Un_requisito_con_no_aplica_no_caduca_ni_avisa_aunque_traiga_una_fecha_pasada_o_proxima()
    {
        // Q11 (DECISION_LOG): el «No aplica» vale desde que se marca y un requisito marcado no caduca.
        foreach (var dias in new[] { -30, 7, 30 })
        {
            ReglaCaducidadInbound.Clasificar(
                EstadoAptitudInbound.Apto, null, Hoy.AddDays(dias), noAplica: true, loFijaOtroContrato: false, Hoy).Should().BeNull();
        }
    }

    [Fact]
    public void Un_estado_fijado_por_otro_contrato_o_sin_fecha_no_emite()
    {
        ReglaCaducidadInbound.Clasificar(
            EstadoAptitudInbound.NoApto, CausaNoAptitudInbound.Vencido, Hoy.AddDays(-1), noAplica: false, loFijaOtroContrato: true, Hoy)
            .Should().BeNull();
        ReglaCaducidadInbound.Clasificar(
            EstadoAptitudInbound.Apto, null, null, noAplica: false, loFijaOtroContrato: false, Hoy).Should().BeNull();
    }

    [Fact]
    public void Las_olas_son_las_del_selector_de_reclamacion()
    {
        OlasAvisoVencimientoInbound.Dias.Should().BeEquivalentTo(
            new[] { 30, 15, 7 }, "son los valores de OlaAvisoVencimientoInbound, los de IN-52a");
    }

    // ── Claves ──────────────────────────────────────────────────────────────────

    [Fact]
    public void La_clave_es_determinista_distingue_ola_y_fecha_y_cabe_en_la_columna()
    {
        var contrato = Guid.NewGuid();
        var tipo = Guid.NewGuid();
        var vence = new DateOnly(2027, 1, 4);

        var porVencer30 = new CaducidadInbound(TipoCaducidadInbound.PorVencer, OlaAvisoVencimientoInbound.Dias30, false);
        var porVencer15 = new CaducidadInbound(TipoCaducidadInbound.PorVencer, OlaAvisoVencimientoInbound.Dias15, false);
        var a = ClavesDeCaducidadInbound.De(contrato, null, tipo, vence, porVencer30);

        a.Should().Be(ClavesDeCaducidadInbound.De(contrato, null, tipo, vence, porVencer30));
        a.Should().NotBe(ClavesDeCaducidadInbound.De(contrato, null, tipo, vence, porVencer15));
        a.Should().NotBe(ClavesDeCaducidadInbound.De(contrato, null, tipo, vence.AddDays(1), porVencer30));
        a.Should().NotBe(ClavesDeCaducidadInbound.De(contrato, Guid.NewGuid(), tipo, vence, porVencer30));
        a.Length.Should().BeLessThan(200);
    }

    [Fact]
    public void La_clave_de_un_caducado_distingue_la_fase_de_tolerancia_de_la_de_fuera()
    {
        var contrato = Guid.NewGuid();
        var tipo = Guid.NewGuid();
        var vence = new DateOnly(2027, 1, 4);

        var enTolerancia = ClavesDeCaducidadInbound.De(
            contrato, null, tipo, vence, new CaducidadInbound(TipoCaducidadInbound.Caducado, null, EnTolerancia: true));
        var fuera = ClavesDeCaducidadInbound.De(
            contrato, null, tipo, vence, new CaducidadInbound(TipoCaducidadInbound.Caducado, null, EnTolerancia: false));

        enTolerancia.Should().NotBe(fuera);
        fuera.Length.Should().BeLessThan(200);
    }

    // ── Emisión ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Con_la_cadena_apagada_no_emite_nada_aunque_haya_documentos_vencidos()
    {
        Dar(_seguro, venc: Hoy.AddDays(-20));

        var resultado = await Emitir();

        resultado.CadenaApagada.Should().BeTrue();
        _bandeja.Registrados.Should().BeEmpty();
        _unidad.VecesGuardado.Should().Be(0);
    }

    [Theory]
    [InlineData(ModoCadena.Activa)]
    [InlineData(ModoCadena.SoloProponer)]
    public async Task Con_la_cadena_encendida_emite_el_por_vencer_con_su_ola(ModoCadena modo)
    {
        Encender(modo);
        Dar(_seguro, venc: Hoy.AddDays(15));

        var resultado = await Emitir();

        resultado.Should().Be(new ResultadoEmisionCaducidades(false, 0, 1, 0));
        var evento = _bandeja.Registrados.Should().ContainSingle().Subject.Evento.Should().BeOfType<DocumentoPorVencer>().Subject;
        evento.Ola.Should().Be(OlaAvisoVencimientoInbound.Dias15);
        evento.Vencimiento.Should().Be(Hoy.AddDays(15));
        evento.ContratoAccesoId.Should().Be(_contrato.Id);
        evento.TipoDocumentoId.Should().Be(_seguro.Id);
        evento.Sujeto.Should().Be(SujetoDelRequisitoInbound.EmpresaContratista);
        evento.Tipo.Should().Be("Inbound.DocumentoPorVencer");
    }

    [Fact]
    public async Task Una_conclusion_anterior_al_corte_protege_el_requisito_sin_acreditarlo_ni_permitir_tolerancia()
    {
        Encender(ModoCadena.Activa);
        var corte = AhoraUtc.AddHours(-1);
        _contrato.AnadirParticipacion(Guid.NewGuid(), Hoy.AddDays(-2));
        _contrato.RetirarParticipacion(_contrato.EmpresaContratistaId, Hoy.AddDays(-1), _usuario, corte.AddDays(-1));
        _contrato.AnadirParticipacion(_contrato.EmpresaContratistaId, Hoy, TratamientoRequisitosReingreso.Limpiar, _usuario, corte);
        var tipo = Tipo("Certificado", AmbitoAplicacion.Trabajador, GrupoTipoDocumento.HabilitacionesYOficios,
            SensibilidadDocumental.DatosPersonales);
        Requisito(tipo, ModoVigenciaRequisito.LaPoneElDocumento, null, tolerancia: 5);
        var trabajador = Guid.NewGuid();
        Dar(tipo, venc: Hoy.AddDays(10), conclusion: ConclusionAptitud.Apto, trabajador: trabajador, subida: corte.AddDays(-2));
        Dar(tipo, venc: Hoy.AddDays(-1), trabajador: trabajador, subida: corte.AddMinutes(1));

        var evidencias = new EvidenciasQueryContextFalso(_evidencias, _confirmadas);
        var contrato = (await ValoracionCumplimientoInbound.ValorarCentroAsync(_contratos, evidencias,
            _plantillasConsulta, _tipos, new AlcanceDatosServiceFalso(), _contrato.CentroId, Hoy,
            evidencias.EvidenciasDeTrabajadoresParaCaducidades(Hoy), CancellationToken.None)).Single();
        var valorado = contrato.Requisitos.Single(r => r.TipoDocumentoId == tipo.Id).Valorado;
        valorado.RevelaSalud.Should().BeTrue();
        valorado.Resultado.Estado.Should().Be(EstadoAptitudInbound.NoApto);
        await Emitir();
        _bandeja.Registrados.Should().BeEmpty();
    }

    [Theory]
    [InlineData(TratamientoRequisitosReingreso.Conservar)]
    [InlineData(TratamientoRequisitosReingreso.Rechazar)]
    [InlineData(TratamientoRequisitosReingreso.Limpiar)]
    public async Task Solo_avisa_del_vencimiento_que_acredita_tras_la_reincorporacion(TratamientoRequisitosReingreso tratamiento)
    {
        Encender(ModoCadena.Activa);
        var corte = AhoraUtc.AddHours(-1);
        _contrato.AnadirParticipacion(Guid.NewGuid(), Hoy.AddDays(-2));
        _contrato.RetirarParticipacion(_contrato.EmpresaContratistaId, Hoy.AddDays(-1), _usuario, corte.AddDays(-1));
        _contrato.AnadirParticipacion(_contrato.EmpresaContratistaId, Hoy, tratamiento, _usuario, corte);
        Dar(_seguro, venc: Hoy.AddDays(7), subida: corte.AddDays(-2));
        await Emitir();
        _bandeja.Registrados.Should().HaveCount(tratamiento == TratamientoRequisitosReingreso.Conservar ? 1 : 0);

        Dar(_seguro, venc: Hoy.AddDays(15), subida: corte.AddMinutes(1));
        await Emitir();
        _bandeja.Registrados.Select(r => r.Evento).OfType<DocumentoPorVencer>()
            .Should().Contain(r => r.Vencimiento == Hoy.AddDays(15));
    }

    [Fact]
    public async Task Tras_el_reingreso_solo_avisa_de_la_subida_posterior_con_asignacion_confirmada()
    {
        Encender(ModoCadena.Activa);
        var corte = AhoraUtc.AddHours(-1);
        _contrato.AnadirParticipacion(Guid.NewGuid(), Hoy.AddDays(-2));
        _contrato.RetirarParticipacion(_contrato.EmpresaContratistaId, Hoy.AddDays(-1), _usuario, corte.AddDays(-1));
        _contrato.AnadirParticipacion(_contrato.EmpresaContratistaId, Hoy, TratamientoRequisitosReingreso.Limpiar, _usuario, corte);
        var curso = Tipo("Curso", AmbitoAplicacion.Trabajador, GrupoTipoDocumento.HabilitacionesYOficios);
        Requisito(curso, ModoVigenciaRequisito.LaPoneElDocumento, null);
        var confirmado = Guid.NewGuid();
        Dar(curso, venc: Hoy.AddDays(7), trabajador: Guid.NewGuid(), subida: corte.AddDays(-2));
        Dar(curso, venc: Hoy.AddDays(10), trabajador: Guid.NewGuid(), subida: corte.AddMinutes(1), confirmada: false);
        Dar(curso, venc: Hoy.AddDays(15), trabajador: confirmado, subida: corte.AddMinutes(1));

        await Emitir();

        var aviso = _bandeja.Registrados.Should().ContainSingle().Subject.Evento.Should().BeOfType<DocumentoPorVencer>().Subject;
        aviso.TrabajadorOrigenId.Should().Be(confirmado);
        aviso.Vencimiento.Should().Be(Hoy.AddDays(15));
    }

    [Fact]
    public async Task Solo_emiten_la_Empresa_y_la_evidencia_confirmada_del_contrato_aun_exigible()
    {
        Encender(ModoCadena.SoloProponer);
        var curso = Tipo("Curso", AmbitoAplicacion.Trabajador, GrupoTipoDocumento.HabilitacionesYOficios);
        Requisito(curso, ModoVigenciaRequisito.LaPoneElDocumento, null);
        var confirmado = Guid.NewGuid();
        Dar(_seguro, venc: Hoy.AddDays(-120));
        Dar(curso, venc: Hoy.AddDays(-100), trabajador: confirmado);
        // Una renovación sin confirmación no sustituye al vencido que aún cuenta.
        Dar(curso, venc: Hoy.AddDays(10), trabajador: confirmado, confirmada: false);
        Dar(curso, venc: Hoy.AddDays(-2), trabajador: Guid.NewGuid(), confirmada: false);
        Dar(curso, venc: Hoy.AddDays(7), trabajador: Guid.NewGuid(), confirmada: false);

        (await Emitir()).Should().Be(new ResultadoEmisionCaducidades(false, 2, 0, 0));
        (await Emitir(Hoy.AddDays(1))).Should().Be(new ResultadoEmisionCaducidades(false, 0, 0, 2));
        var hechos = _bandeja.Registrados.Select(e => e.Evento).OfType<DocumentoCaducado>().ToList();
        hechos.Should().ContainSingle(e => e.TrabajadorOrigenId == null && e.TipoDocumentoId == _seguro.Id);
        hechos.Should().ContainSingle(e => e.TrabajadorOrigenId == confirmado && e.Vencimiento == Hoy.AddDays(-100));
    }

    [Fact]
    public async Task El_Centro_envia_en_una_sola_llamada_todas_y_solo_las_evidencias_de_Trabajador()
    {
        var curso = Tipo("Curso", AmbitoAplicacion.Trabajador, GrupoTipoDocumento.HabilitacionesYOficios);
        Requisito(curso, ModoVigenciaRequisito.LaPoneElDocumento, null);
        Dar(_seguro, venc: Hoy.AddDays(-1));
        for (var i = 0; i < 128; i++)
            Dar(curso, venc: Hoy.AddDays(-1), trabajador: Guid.NewGuid());

        var lotes = new List<Guid[]>();
        await ValoracionCumplimientoInbound.ValorarCentroAsync(_contratos, new EvidenciasQueryContextFalso(_evidencias),
            _plantillasConsulta, _tipos, new AlcanceDatosServiceFalso(), _contrato.CentroId, Hoy,
            (ids, _) =>
            {
                lotes.Add(ids);
                return Task.FromResult(ids);
            }, CancellationToken.None);

        lotes.Should().ContainSingle().Which.Should().BeEquivalentTo(_confirmadas);
    }

    [Fact]
    public async Task Repetir_la_pasada_el_mismo_dia_no_duplica_los_hechos()
    {
        Encender(ModoCadena.Activa);
        Dar(_seguro, venc: Hoy.AddDays(7));
        var formacion = Tipo("Carné de operador", AmbitoAplicacion.Empresa, GrupoTipoDocumento.HabilitacionesYOficios);
        Requisito(formacion, ModoVigenciaRequisito.LaPoneElDocumento, null);
        Dar(formacion, venc: Hoy.AddDays(-2));

        var primera = await Emitir();
        var segunda = await Emitir();

        primera.Should().Be(new ResultadoEmisionCaducidades(false, 1, 1, 0));
        segunda.Should().Be(new ResultadoEmisionCaducidades(false, 0, 0, 2), "los dos hechos ya estaban en la bandeja");
        _bandeja.Registrados.Should().HaveCount(2);
    }

    [Fact]
    public async Task El_caducado_se_emite_una_sola_vez_aunque_el_servicio_corra_otros_dias()
    {
        Encender(ModoCadena.Activa);
        Dar(_seguro, venc: Hoy.AddDays(-1));

        await Emitir(Hoy);
        await Emitir(Hoy.AddDays(1));
        await Emitir(Hoy.AddDays(30));

        var caducado = _bandeja.Registrados.Should().ContainSingle().Subject.Evento.Should().BeOfType<DocumentoCaducado>().Subject;
        caducado.Vencimiento.Should().Be(Hoy.AddDays(-1));
        caducado.EnTolerancia.Should().BeFalse();
    }

    [Fact]
    public async Task Frontera_del_dia_el_dia_del_vencimiento_no_emite_y_al_siguiente_caduca()
    {
        Encender(ModoCadena.Activa);
        Dar(_seguro, venc: Hoy);

        (await Emitir(Hoy)).Should().Be(new ResultadoEmisionCaducidades(false, 0, 0, 0));
        (await Emitir(Hoy.AddDays(1))).Should().Be(new ResultadoEmisionCaducidades(false, 1, 0, 0));
    }

    [Fact]
    public async Task Un_documento_renovado_que_vuelve_a_vencer_emite_otro_hecho()
    {
        Encender(ModoCadena.Activa);
        Dar(_seguro, venc: Hoy.AddDays(-1));
        await Emitir();
        Dar(_seguro, venc: Hoy.AddDays(30));

        // El valorador se queda con el mejor documento: el renovado, que ahora avisa a 30 días.
        var resultado = await Emitir();

        resultado.PorVencer.Should().Be(1);
        _bandeja.Registrados.Select(r => r.Evento.GetType()).Should().BeEquivalentTo(
            new[] { typeof(DocumentoCaducado), typeof(DocumentoPorVencer) });
    }

    [Theory]
    [InlineData(-3)]   // caducó hace 3 días: sin salud sería un DocumentoCaducado
    [InlineData(10)]   // vence dentro de 10 días: sin salud sería un DocumentoPorVencer de la ola de 15
    [InlineData(30)]
    public async Task Un_tipo_que_revela_salud_no_emite_ningun_hecho_ni_caducado_ni_por_vencer(int diasHastaElVencimiento)
    {
        // Art. 9 RGPD, falla cerrado: que el hecho exista ya delataría la conclusión médica. Pendiente de decisión de producto
        // (hecho neutro).
        Encender(ModoCadena.Activa);
        var pilar = Guid.NewGuid();
        var aptitud = Tipo("Certificado de aptitud médica", AmbitoAplicacion.Trabajador, GrupoTipoDocumento.VigilanciaDeLaSalud,
            SensibilidadDocumental.CategoriaEspecialSalud);
        aptitud.EstablecerSoloConclusionAptitud(true);
        Requisito(aptitud, ModoVigenciaRequisito.Fija, 12);
        // Control positivo: un tipo sin salud, en el mismo contrato y de otro Trabajador, caducado, sí emite.
        var formacion = Tipo("Carné de operador", AmbitoAplicacion.Trabajador, GrupoTipoDocumento.HabilitacionesYOficios,
            SensibilidadDocumental.DatosPersonales);
        Requisito(formacion, ModoVigenciaRequisito.LaPoneElDocumento, null);
        Dar(_seguro, venc: Hoy.AddDays(100));
        Dar(formacion, venc: Hoy.AddDays(-2), trabajador: pilar);
        // Fija 12 meses: vence emision + 12 meses.
        Dar(aptitud, emision: Hoy.AddMonths(-12).AddDays(diasHastaElVencimiento), conclusion: ConclusionAptitud.Apto, trabajador: pilar);
        _contratos.AlLeerAsignaciones = _ => throw new InvalidOperationException("Caducidades no tiene usuario firmado.");

        var resultado = await Emitir();

        resultado.Should().Be(new ResultadoEmisionCaducidades(false, 1, 0, 0), "solo el carné sin salud caducó");
        var emitido = _bandeja.Registrados.Should().ContainSingle().Subject.Evento.Should().BeOfType<DocumentoCaducado>().Subject;
        emitido.TipoDocumentoId.Should().Be(formacion.Id, "ninguno de los hechos es del certificado de aptitud");
    }

    // ── Olas recuperables ───────────────────────────────────────────────────────

    [Fact]
    public async Task Un_dia_saltado_emite_la_ola_que_lo_cubre_una_sola_vez_y_el_dia_siguiente_no_la_repite()
    {
        Encender(ModoCadena.Activa);
        Dar(_seguro, venc: Hoy.AddDays(6)); // el servicio no corrió el día en que faltaban 7

        (await Emitir(Hoy)).Should().Be(new ResultadoEmisionCaducidades(false, 0, 1, 0));
        (await Emitir(Hoy.AddDays(1))).Should().Be(new ResultadoEmisionCaducidades(false, 0, 0, 1), "faltan 5: la misma ola de 7");

        var evento = _bandeja.Registrados.Should().ContainSingle().Subject.Evento.Should().BeOfType<DocumentoPorVencer>().Subject;
        evento.Ola.Should().Be(OlaAvisoVencimientoInbound.Dias7);
        evento.Vencimiento.Should().Be(Hoy.AddDays(6));
    }

    [Fact]
    public async Task Un_documento_validado_despues_de_la_pasada_emite_su_ola_y_las_siguientes_olas_siguen_emitiendo()
    {
        Encender(ModoCadena.Activa);
        (await Emitir(Hoy)).Should().Be(new ResultadoEmisionCaducidades(false, 0, 0, 0), "todavía no hay documento validado");
        Dar(_seguro, venc: Hoy.AddDays(28)); // se valida cuando ya pasó el día de la ola de 30

        (await Emitir(Hoy)).Should().Be(new ResultadoEmisionCaducidades(false, 0, 1, 0));
        (await Emitir(Hoy.AddDays(1))).Should().Be(new ResultadoEmisionCaducidades(false, 0, 0, 1), "faltan 27: la misma ola de 30");
        (await Emitir(Hoy.AddDays(13))).Should().Be(new ResultadoEmisionCaducidades(false, 0, 1, 0), "faltan 15: ola nueva");
        (await Emitir(Hoy.AddDays(14))).Should().Be(new ResultadoEmisionCaducidades(false, 0, 0, 1));

        _bandeja.Registrados.Select(r => ((DocumentoPorVencer)r.Evento).Ola).Should().BeEquivalentTo(
            new[] { OlaAvisoVencimientoInbound.Dias30, OlaAvisoVencimientoInbound.Dias15 });
    }

    [Fact]
    public async Task A_mas_de_30_dias_no_emite_nada()
    {
        Encender(ModoCadena.Activa);
        Dar(_seguro, venc: Hoy.AddDays(31));

        (await Emitir()).Should().Be(new ResultadoEmisionCaducidades(false, 0, 0, 0));
    }

    // ── Fin de la tolerancia ────────────────────────────────────────────────────

    private (TipoDocumento Carne, TipoDocumento Aptitud) CarneConEquivalenteMedicoArchivado()
    {
        Encender(ModoCadena.Activa);
        Dar(_seguro, venc: Hoy.AddDays(100));
        var carne = Tipo("Carné de montador", AmbitoAplicacion.Trabajador, GrupoTipoDocumento.HabilitacionesYOficios);
        var requisito = Requisito(carne, ModoVigenciaRequisito.LaPoneElDocumento, null, tolerancia: 15);
        var aptitud = Tipo("Certificado de aptitud médica", AmbitoAplicacion.Trabajador, GrupoTipoDocumento.VigilanciaDeLaSalud,
            SensibilidadDocumental.CategoriaEspecialSalud);
        aptitud.EstablecerSoloConclusionAptitud(true);
        _plantillasConsulta.Equivalencias.Add(EquivalenciaDocumental.Crear(aptitud, requisito));
        aptitud.Archivar(sustituto: null);
        return (carne, aptitud);
    }

    [Theory]
    [InlineData(ConclusionAptitud.Apto)]
    [InlineData(ConclusionAptitud.NoApto)]
    public async Task El_carne_en_tolerancia_emite_su_caducidad_con_fecha_aunque_haya_un_equivalente_medico_archivado(
        ConclusionAptitud conclusion)
    {
        var (carne, aptitud) = CarneConEquivalenteMedicoArchivado();
        var pilar = Guid.NewGuid();
        Dar(carne, venc: Hoy.AddDays(-7), trabajador: pilar);
        Dar(aptitud, venc: Hoy.AddDays(conclusion == ConclusionAptitud.Apto ? 30 : -30), conclusion: conclusion, trabajador: pilar);

        (await Emitir()).Should().Be(new ResultadoEmisionCaducidades(false, 1, 0, 0));

        var hecho = _bandeja.Registrados.Should().ContainSingle().Subject.Evento.Should().BeOfType<DocumentoCaducado>().Subject;
        hecho.TipoDocumentoId.Should().Be(carne.Id);
        hecho.TrabajadorOrigenId.Should().Be(pilar);
        hecho.EnTolerancia.Should().BeTrue();
        hecho.Vencimiento.Should().Be(Hoy.AddDays(-7));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Ni_los_avisos_ni_el_historial_delatan_un_No_apto_del_equivalente_archivado(bool ajeno, bool vigente)
    {
        var (carne, aptitud) = CarneConEquivalenteMedicoArchivado();
        var otro = ContratoAcceso.Crear(_contrato.ClienteEmpresarialId, _contrato.CentroId, Guid.NewGuid(), Hoy, null, null);
        otro.VincularTenantContratista(_tenantContratista);
        otro.Suspender();
        _contratos.ListaContratos.Add(otro);
        var identidad = Tipo("Otro carné", AmbitoAplicacion.Trabajador, GrupoTipoDocumento.HabilitacionesYOficios);
        // Parejas con y sin conclusión. El carné fuera de tolerancia daría un aviso si se filtrase la diferencia.
        foreach (var vencido in new[] { false, true })
        {
            foreach (var conConclusion in new[] { false, true })
            {
                var trabajador = Guid.NewGuid();
                Dar(vencido ? carne : identidad, venc: Hoy.AddDays(-30), trabajador: trabajador);
                if (conConclusion)
                    Dar(aptitud, venc: Hoy.AddDays(vigente ? 10 : -10), conclusion: ConclusionAptitud.NoApto,
                        trabajador: trabajador, contrato: ajeno ? otro : _contrato);
            }
        }

        (await Emitir()).Should().Be(new ResultadoEmisionCaducidades(false, 0, 0, 0));
        _bandeja.Registrados.Should().BeEmpty();
        var contexto = new CumplimientoFalso();
        await CrearSuscriptor(contexto).ProcesarAsync(new EventoBandejaSalidaLeido(Guid.NewGuid(),
            RecalcularCumplimientoInbound.TipoEstable, 1, _contrato.Id, "{}", AhoraUtc), CancellationToken.None);

        var filas = contexto.Actuales.Where(e => e.TipoDocumentoId == carne.Id).ToList();
        filas.Should().HaveCount(4).And.OnlyContain(e => e.Estado == nameof(EstadoAptitudInbound.NoApto)
            && e.SoloEstadoActual && e.Causa == null && e.Vencimiento == null && e.Revision == 1);
        contexto.Historial.Should().NotContain(c => filas.Any(e => e.Id == c.EstadoCumplimientoId));
    }

    [Fact]
    public async Task Con_tolerancia_emite_un_caducado_al_vencer_y_otro_fuera_de_tolerancia_al_acabar_esta()
    {
        Encender(ModoCadena.Activa);
        var carne = Tipo("Carné de operador", AmbitoAplicacion.Empresa, GrupoTipoDocumento.HabilitacionesYOficios);
        Requisito(carne, ModoVigenciaRequisito.LaPoneElDocumento, null, tolerancia: 5);
        Dar(carne, venc: Hoy);

        (await Emitir(Hoy)).Should().Be(new ResultadoEmisionCaducidades(false, 0, 0, 0), "el día del vencimiento todavía vale");
        (await Emitir(Hoy.AddDays(1))).Should().Be(new ResultadoEmisionCaducidades(false, 1, 0, 0));
        (await Emitir(Hoy.AddDays(5))).Should().Be(new ResultadoEmisionCaducidades(false, 0, 0, 1), "último día de tolerancia: nada nuevo");
        (await Emitir(Hoy.AddDays(6))).Should().Be(new ResultadoEmisionCaducidades(false, 1, 0, 0), "acabó la tolerancia");
        (await Emitir(Hoy.AddDays(7))).Should().Be(new ResultadoEmisionCaducidades(false, 0, 0, 1));

        var caducados = _bandeja.Registrados.Select(r => r.Evento).OfType<DocumentoCaducado>().ToList();
        caducados.Select(c => c.EnTolerancia).Should().Equal(true, false);
        caducados.Select(c => c.ClaveIdempotencia).Distinct().Should().HaveCount(2, "cada fase tiene su propia clave");
        caducados.Should().OnlyContain(c => c.Vencimiento == Hoy);
    }

    [Fact]
    public async Task Pasar_directamente_a_fuera_de_tolerancia_emite_solo_el_de_fuera()
    {
        Encender(ModoCadena.Activa);
        var carne = Tipo("Carné de operador", AmbitoAplicacion.Empresa, GrupoTipoDocumento.HabilitacionesYOficios);
        Requisito(carne, ModoVigenciaRequisito.LaPoneElDocumento, null, tolerancia: 5);
        Dar(carne, venc: Hoy);

        // El servicio estuvo parado durante toda la tolerancia.
        (await Emitir(Hoy.AddDays(9))).Should().Be(new ResultadoEmisionCaducidades(false, 1, 0, 0));

        _bandeja.Registrados.Should().ContainSingle().Subject.Evento.Should().BeOfType<DocumentoCaducado>()
            .Which.EnTolerancia.Should().BeFalse();
    }

    [Fact]
    public async Task Sin_tolerancia_un_unico_caducado_fuera_de_tolerancia()
    {
        Encender(ModoCadena.Activa);
        Dar(_seguro, venc: Hoy.AddDays(-1));

        await Emitir(Hoy);
        await Emitir(Hoy.AddDays(1));

        _bandeja.Registrados.Should().ContainSingle().Subject.Evento.Should().BeOfType<DocumentoCaducado>()
            .Which.EnTolerancia.Should().BeFalse();
    }

    // ── «No aplica» persistido (ExcepcionRequisito) ─────────────────────────────

    [Fact]
    public async Task Un_No_aplica_persistido_vale_solo_desde_que_se_marca_y_no_retira_lo_ya_emitido()
    {
        // DECISION_LOG Q11: el «No aplica» vale desde que se marca; un requisito marcado no caduca ni avisa.
        Encender(ModoCadena.Activa);
        var carne = Tipo("Carné de operador", AmbitoAplicacion.Empresa, GrupoTipoDocumento.HabilitacionesYOficios);
        var requisito = Requisito(carne, ModoVigenciaRequisito.LaPoneElDocumento, null);
        Dar(carne, venc: Hoy.AddDays(10));
        Dar(_seguro, venc: Hoy.AddDays(100));

        // Antes de marcarlo avisa (vence dentro de 10 días: ola de 15).
        (await Emitir(Hoy)).Should().Be(new ResultadoEmisionCaducidades(false, 0, 1, 0));

        var marcadoEl = Hoy.AddDays(1);
        _plantillasConsulta.Excepciones.Add(ExcepcionRequisito.Marcar(
            _contrato.Id, requisito, sujetoId: null, "Lo cubre la obra principal", "Ana Ruiz", "Directora de PRL", Guid.NewGuid(),
            _usuario, vigenteDesde: marcadoEl, vigenteHasta: null, hoy: marcadoEl));

        // El día antes de que valga no cambia nada (ya estaba emitido); desde que se marca, ni caduca ni avisa.
        (await Emitir(Hoy)).Should().Be(new ResultadoEmisionCaducidades(false, 0, 0, 1));
        (await Emitir(Hoy.AddDays(8))).Should().Be(new ResultadoEmisionCaducidades(false, 0, 0, 0), "faltan 2 días: avisaría la ola de 7");
        (await Emitir(Hoy.AddDays(11))).Should().Be(new ResultadoEmisionCaducidades(false, 0, 0, 0), "vencido: caducaría");

        _bandeja.Registrados.Should().ContainSingle("lo emitido antes de marcarlo no se retira");
    }

    [Fact]
    public async Task Un_contrato_que_no_cuenta_hoy_no_emite()
    {
        Encender(ModoCadena.Activa);
        Dar(_seguro, venc: Hoy.AddDays(-5));
        _contrato.Suspender();

        (await Emitir()).Should().Be(new ResultadoEmisionCaducidades(false, 0, 0, 0));
    }

    // El historial se consulta a fecha también después de dar de baja el Centro: su contrato sigue activo y se sigue recalculando.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task El_suscriptor_materializa_el_caducado_y_repetir_el_mismo_evento_no_duplica_el_historial(bool conElCentroDeBaja)
    {
        if (conElCentroDeBaja)
            _contratos.CentrosDeBaja.Add(_contrato.CentroId);
        Encender(ModoCadena.Activa);
        Dar(_seguro, venc: Hoy.AddDays(-1));
        await Emitir(Hoy);
        var hecho = _bandeja.Registrados.Should().ContainSingle().Subject.Evento;
        var evento = new EventoBandejaSalidaLeido(Guid.NewGuid(), hecho.Tipo, hecho.VersionEsquema, hecho.AgregadoId, "{}", AhoraUtc);
        var contexto = new CumplimientoFalso();
        var suscriptor = CrearSuscriptor(contexto);

        foreach (var entrega in new[] { evento, evento })
        {
            if (suscriptor.Atiende(entrega.Tipo))
                await suscriptor.ProcesarAsync(entrega, CancellationToken.None);
        }

        contexto.Actuales.Should().ContainSingle().Which.Estado.Should().Be(nameof(EstadoAptitudInbound.NoApto));
        var cambio = contexto.Historial.Should().ContainSingle().Which;
        cambio.Causa.Should().Be(nameof(CausaNoAptitudInbound.Vencido));
        cambio.FechaEfecto.Should().Be(DiaDeNegocio.Hoy(new RelojCumplimiento()));
    }

    [Fact]
    public async Task Dos_participaciones_TEC_materializan_solo_sus_evidencias_como_el_informe_por_Participacion()
    {
        var segunda = _contrato.AnadirParticipacion(Guid.NewGuid(), Hoy);
        // Prepara en memoria otro vínculo TEC. La guarda de la base todavía reserva su alta a un incremento posterior.
        typeof(ParticipacionContratoAcceso).GetProperty(nameof(ParticipacionContratoAcceso.TenantContratistaId))!
            .SetValue(segunda, Guid.NewGuid());
        Dar(_seguro, venc: Hoy.AddDays(10));
        var formacion = Tipo("Curso de manejo de equipos", AmbitoAplicacion.Trabajador, GrupoTipoDocumento.HabilitacionesYOficios);
        Requisito(formacion, ModoVigenciaRequisito.LaPoneElDocumento, null);
        Dar(formacion, venc: Hoy.AddDays(10), trabajador: Guid.NewGuid());

        var contexto = new CumplimientoFalso();
        await CrearSuscriptor(contexto).ProcesarAsync(new(Guid.NewGuid(), RecalcularCumplimientoInbound.TipoEstable,
            1, _contrato.Id, "{}", AhoraUtc), CancellationToken.None);

        var datos = await ValoracionCumplimientoInbound.CargarCentrosAsync(_contratos, new EvidenciasQueryContextFalso(_evidencias),
            _plantillasConsulta, _tipos, new AlcanceDatosServiceFalso(), [_contrato.CentroId], Hoy,
            CancellationToken.None, confirmadasDeProceso: (ids, _) => Task.FromResult(ids));
        var valoraciones = ValoracionCumplimientoInbound.ValorarPorParticipacion(datos.Single(), Hoy);
        contexto.Actuales.Should().HaveCount(3);
        contexto.Actuales.Where(e => e.ParticipacionId != segunda.Id).Should().HaveCount(2)
            .And.OnlyContain(e => e.Estado == nameof(EstadoAptitudInbound.Apto));
        var sinSeguro = contexto.Actuales.Single(e => e.ParticipacionId == segunda.Id);
        sinSeguro.TipoDocumentoId.Should().Be(_seguro.Id);
        sinSeguro.Causa.Should().Be(nameof(CausaNoAptitudInbound.SinDocumentoValidado));
        foreach (var participacion in _contrato.Participaciones)
        {
            var alVuelo = valoraciones.Single(v => v.Participacion.Id == participacion.Id).Requisitos;
            contexto.Actuales.Where(e => e.ParticipacionId == participacion.Id)
                .Select(e => (e.TipoDocumentoId, e.TrabajadorOrigenId, e.Estado, e.Causa, e.Vencimiento))
                .Should().BeEquivalentTo(alVuelo.Select(r => (r.TipoDocumentoId, r.TrabajadorOrigenId ?? Guid.Empty,
                    r.Valorado.Resultado.Estado.ToString(), r.Valorado.Resultado.Causa?.ToString(), r.Valorado.Resultado.Vencimiento)));
        }
    }

    [Fact]
    public async Task Una_conclusion_transcrita_solo_mantiene_el_estado_actual_tambien_al_retirar_el_requisito()
    {
        var tipo = Tipo("Certificado transcrito", AmbitoAplicacion.Trabajador, GrupoTipoDocumento.HabilitacionesYOficios);
        Requisito(tipo, ModoVigenciaRequisito.LaPoneElDocumento, null);
        Dar(tipo, venc: Hoy.AddDays(10), conclusion: ConclusionAptitud.Apto, trabajador: Guid.NewGuid());
        var contexto = new CumplimientoFalso();
        var suscriptor = CrearSuscriptor(contexto);
        var evento = new EventoBandejaSalidaLeido(Guid.NewGuid(), RecalcularCumplimientoInbound.TipoEstable,
            1, _contrato.Id, "{}", AhoraUtc);

        await suscriptor.ProcesarAsync(evento, CancellationToken.None);

        var fila = contexto.Actuales.Single(e => e.TipoDocumentoId == tipo.Id);
        fila.Estado.Should().Be(nameof(EstadoAptitudInbound.Apto));
        fila.Vencimiento.Should().BeNull();
        contexto.Historial.Should().NotContain(c => c.EstadoCumplimientoId == fila.Id);

        _contrato.Suspender();
        await suscriptor.ProcesarAsync(evento with { Id = Guid.NewGuid() }, CancellationToken.None);

        fila.Estado.Should().BeNull();
        contexto.Historial.Should().NotContain(c => c.EstadoCumplimientoId == fila.Id);
    }

    [Fact]
    public async Task Un_No_aplica_de_salud_en_el_primer_recalculo_solo_materializa_el_estado_actual()
    {
        var aptitud = Tipo("Certificado de aptitud médica", AmbitoAplicacion.Trabajador, GrupoTipoDocumento.VigilanciaDeLaSalud,
            SensibilidadDocumental.CategoriaEspecialSalud);
        aptitud.EstablecerSoloConclusionAptitud(true);
        var requisito = Requisito(aptitud, ModoVigenciaRequisito.Fija, 12);
        var trabajador = Guid.NewGuid();
        var formacion = Tipo("Curso de manejo de equipos", AmbitoAplicacion.Trabajador, GrupoTipoDocumento.HabilitacionesYOficios);
        Requisito(formacion, ModoVigenciaRequisito.LaPoneElDocumento, null);
        Dar(formacion, venc: Hoy.AddDays(10), trabajador: trabajador);
        _plantillasConsulta.Excepciones.Add(ExcepcionRequisito.Marcar(
            _contrato.Id, requisito, trabajador, "Lo cubre la obra principal", "Ana Ruiz", "Directora de PRL", Guid.NewGuid(),
            _usuario, vigenteDesde: Hoy, vigenteHasta: null, hoy: Hoy));
        var contexto = new CumplimientoFalso();

        await CrearSuscriptor(contexto).ProcesarAsync(new(Guid.NewGuid(), RecalcularCumplimientoInbound.TipoEstable,
            1, _contrato.Id, "{}", AhoraUtc), CancellationToken.None);

        var fila = contexto.Actuales.Single(e => e.TipoDocumentoId == aptitud.Id && e.TrabajadorOrigenId == trabajador);
        fila.Estado.Should().Be(nameof(EstadoAptitudInbound.Apto));
        fila.SoloEstadoActual.Should().BeTrue();
        fila.Causa.Should().BeNull();
        fila.Vencimiento.Should().BeNull();
        contexto.Historial.Should().NotContain(c => c.EstadoCumplimientoId == fila.Id);
    }

    [Fact]
    public async Task Retirar_una_participacion_solo_da_de_baja_su_proyeccion()
    {
        var vigente = _contrato.Participaciones.Single();
        var retirada = _contrato.AnadirParticipacion(Guid.NewGuid(), Hoy.AddDays(-1));
        typeof(ParticipacionContratoAcceso).GetProperty(nameof(ParticipacionContratoAcceso.TenantContratistaId))!
            .SetValue(retirada, Guid.NewGuid());
        Dar(_seguro, venc: Hoy.AddDays(10));
        Dar(_seguro, venc: Hoy.AddDays(5), origen: retirada.TenantContratistaId);
        var contexto = new CumplimientoFalso();
        var suscriptor = CrearSuscriptor(contexto);
        var evento = new EventoBandejaSalidaLeido(Guid.NewGuid(), RecalcularCumplimientoInbound.TipoEstable,
            1, _contrato.Id, "{}", AhoraUtc);
        await suscriptor.ProcesarAsync(evento, CancellationToken.None);
        var filaVigente = contexto.Actuales.Single(e => e.ParticipacionId == vigente.Id);
        var filaRetirada = contexto.Actuales.Single(e => e.ParticipacionId == retirada.Id);
        var revisionVigente = filaVigente.Revision;
        filaRetirada.Estado.Should().Be(nameof(EstadoAptitudInbound.Apto));
        filaRetirada.Vencimiento.Should().Be(Hoy.AddDays(5));
        filaVigente.Vencimiento.Should().Be(Hoy.AddDays(10));

        _contrato.RetirarParticipacionPorId(retirada.Id, Hoy, _usuario, AhoraUtc);
        await suscriptor.ProcesarAsync(evento with { Id = Guid.NewGuid() }, CancellationToken.None);

        contexto.Actuales.Select(e => e.Id).Should().BeEquivalentTo([filaVigente.Id, filaRetirada.Id]);
        filaVigente.Estado.Should().Be(nameof(EstadoAptitudInbound.Apto));
        filaVigente.Revision.Should().Be(revisionVigente);
        contexto.Historial.Should().ContainSingle(c => c.EstadoCumplimientoId == filaVigente.Id);
        filaRetirada.Estado.Should().BeNull();
        var baja = contexto.Historial.Where(c => c.Estado == null).Should().ContainSingle().Which;
        baja.EstadoCumplimientoId.Should().Be(filaRetirada.Id);
        baja.FechaEfecto.Should().Be(Hoy);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(4, true)]
    public async Task La_renovacion_solo_exige_otra_observacion_si_hubo_un_hueco(int demora, bool hayHueco)
    {
        _contrato.Actualizar(Hoy.AddDays(2), CambioNotasContrato.Conservar, _usuario, AhoraUtc);
        var vencimiento = Hoy.AddDays(30);
        Dar(_seguro, venc: vencimiento);
        var contexto = new CumplimientoFalso();
        var evento = new EventoBandejaSalidaLeido(Guid.NewGuid(), RecalcularCumplimientoInbound.TipoEstable,
            1, _contrato.Id, "{}", AhoraUtc);
        await CrearSuscriptor(contexto).ProcesarAsync(evento, CancellationToken.None);
        var participacion = _contrato.Participaciones.Single().Id;
        var apto = new CumplimientoInboundAFechaDto(EstadoAptitudInbound.Apto, null, vencimiento);
        var renovacion = Hoy.AddDays(demora);
        var instante = DiaDeNegocio.InicioEnUtc(renovacion).AddHours(9);
        _contrato.Renovar(Hoy.AddDays(20), _usuario, instante);
        var aviso = evento with { Id = Guid.NewGuid(), Tipo = RecalcularCumplimientoInbound.TipoVigencia };
        await CrearSuscriptor(contexto, instante).ProcesarAsync(aviso, CancellationToken.None);
        await CrearSuscriptor(contexto, instante).ProcesarAsync(aviso, CancellationToken.None);
        contexto.Vigencias.Should().HaveCount(2);
        contexto.Historial.Should().ContainSingle();
        var consulta = Hoy.AddDays(4);
        var siguiente = consulta.AddDays(1);
        (await ConsultarAsync(contexto, participacion, _seguro.Id, consulta, consulta)).Should().Be(hayHueco ? null : apto);

        await CrearSuscriptor(contexto, DiaDeNegocio.InicioEnUtc(siguiente)).ProcesarAsync(evento, CancellationToken.None);
        (await ConsultarAsync(contexto, participacion, _seguro.Id, Hoy.AddDays(2), siguiente)).Should().Be(apto);
        (await ConsultarAsync(contexto, participacion, _seguro.Id, Hoy.AddDays(3), siguiente)).Should().Be(hayHueco ? null : apto);
        (await ConsultarAsync(contexto, participacion, _seguro.Id, consulta, siguiente)).Should().Be(hayHueco ? null : apto);
        (await ConsultarAsync(contexto, participacion, _seguro.Id, siguiente, siguiente)).Should().Be(apto);
        contexto.Historial.Should().HaveCount(hayHueco ? 2 : 1);
    }

    [Fact]
    public async Task Tras_el_hueco_solo_se_conserva_la_revision_exacta_observada_en_la_nueva_cobertura()
    {
        _contrato.Actualizar(Hoy.AddDays(2), CambioNotasContrato.Conservar, _usuario, AhoraUtc);
        var contexto = new CumplimientoFalso();
        var aviso = new EventoBandejaSalidaLeido(Guid.NewGuid(), RecalcularCumplimientoInbound.TipoVigencia,
            1, _contrato.Id, "{}", AhoraUtc);
        await CrearSuscriptor(contexto).ProcesarAsync(aviso, default);
        var dia = Hoy.AddDays(4);
        var instante = DiaDeNegocio.InicioEnUtc(dia).AddHours(9);
        _contrato.Renovar(Hoy.AddDays(20), _usuario, instante);
        var participacion = _contrato.Participaciones.Single();
        EstadoCumplimientoInbound Observar(DateOnly fecha)
        {
            var estado = new EstadoCumplimientoInbound(_contrato.Id, participacion.Id, participacion.EmpresaContratistaId,
                Guid.Empty, Guid.NewGuid());
            contexto.Agregar(estado);
            contexto.Agregar(estado.Aplicar(nameof(EstadoAptitudInbound.Apto), null, null, fecha)!);
            return estado;
        }

        var anterior = Observar(Hoy);
        var vigente = Observar(dia);
        var sinHistorialActual = Observar(dia);
        sinHistorialActual.Aplicar(nameof(EstadoAptitudInbound.NoApto), null, null, dia, revelaSalud: true);

        await CrearSuscriptor(contexto, instante).ProcesarAsync(aviso with { Id = Guid.NewGuid() }, default);

        anterior.Estado.Should().BeNull();
        vigente.Estado.Should().Be(nameof(EstadoAptitudInbound.Apto));
        sinHistorialActual.Estado.Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task La_correccion_del_mismo_dia_respeta_una_baja_ya_materializada(bool conBaja)
    {
        Dar(_seguro, venc: Hoy.AddDays(10));
        var contexto = new CumplimientoFalso();
        var evento = new EventoBandejaSalidaLeido(Guid.NewGuid(), RecalcularCumplimientoInbound.TipoEstable,
            1, _contrato.Id, "{}", AhoraUtc);
        await CrearSuscriptor(contexto).ProcesarAsync(evento, CancellationToken.None);
        var dia = Hoy.AddDays(2);
        var ahora = DiaDeNegocio.InicioEnUtc(dia);
        var suscriptor = CrearSuscriptor(contexto, ahora);
        _contrato.Actualizar(Hoy, CambioNotasContrato.Conservar, _usuario, ahora);
        var aviso = evento with { Tipo = RecalcularCumplimientoInbound.TipoVigencia };
        await suscriptor.ProcesarAsync(conBaja ? evento : aviso, CancellationToken.None);
        _contrato.Actualizar(null, CambioNotasContrato.Conservar, _usuario, ahora);
        await suscriptor.ProcesarAsync(aviso, CancellationToken.None);
        var participacion = _contrato.Participaciones.Single().Id;
        var apto = new CumplimientoInboundAFechaDto(EstadoAptitudInbound.Apto, null, Hoy.AddDays(10));
        (await ConsultarAsync(contexto, participacion, _seguro.Id, Hoy, dia)).Should().Be(apto);
        (await ConsultarAsync(contexto, participacion, _seguro.Id, dia, dia)).Should().Be(conBaja ? null : apto);
    }

    private Task<CumplimientoInboundAFechaDto?> ConsultarAsync(
        CumplimientoFalso contexto, Guid participacionId, Guid tipo, DateOnly dia, DateOnly hoy) =>
        new ObtenerCumplimientoInboundAFechaQueryHandler(contexto, _contratos, new AlcanceDatosServiceFalso(),
            new AutorizacionInboundQuePermite(), new RelojCumplimiento(DiaDeNegocio.InicioEnUtc(hoy).AddHours(12)))
            .Handle(new(_contrato.Id, participacionId, null, tipo, dia), CancellationToken.None);

    private SuscriptorCumplimientoInbound CrearSuscriptor(CumplimientoFalso contexto, DateTime? ahoraUtc = null) =>
        new(contexto, contexto, _contratos, new EvidenciasQueryContextFalso(_evidencias),
            _plantillasConsulta, _tipos, new RelojCumplimiento(ahoraUtc));

    private sealed class RelojCumplimiento(DateTime? ahoraUtc = null) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(ahoraUtc ?? AhoraUtc);
    }

    private sealed class CumplimientoFalso : IEstadoCumplimientoInboundContext, IEstadoCumplimientoInboundQueryContext
    {
        public List<EstadoCumplimientoInbound> Actuales { get; } = [];
        public List<CambioCumplimientoInbound> Historial { get; } = [];
        public IQueryable<EstadoCumplimientoInbound> EstadosCumplimientoInbound => new TestAsyncQueryable<EstadoCumplimientoInbound>(Actuales.AsQueryable());
        public IQueryable<CambioCumplimientoInbound> CambiosCumplimientoInbound => new TestAsyncQueryable<CambioCumplimientoInbound>(Historial.AsQueryable());
        public List<VigenciaCumplimientoInbound> Vigencias { get; } = [];
        public IQueryable<VigenciaCumplimientoInbound> VigenciasCumplimientoInbound =>
            new TestAsyncQueryable<VigenciaCumplimientoInbound>(Vigencias.AsQueryable());
        public Task<T> EnLecturaConfirmadaAsync<T>(Func<CancellationToken, Task<T>> lectura, CancellationToken ct) => lectura(ct);
        public Task EsperarRecalculoAsync(Guid contratoId) => Task.CompletedTask;
        public void Agregar(VigenciaCumplimientoInbound vigencia) => Vigencias.Add(vigencia);
        public Task SerializarRecalculoAsync(Guid contratoId) => Task.CompletedTask;
        public void Agregar(EstadoCumplimientoInbound estado) => Actuales.Add(estado);
        public void Agregar(CambioCumplimientoInbound cambio) => Historial.Add(cambio);
    }

    // ── Preparación ─────────────────────────────────────────────────────────────

    private Task<ResultadoEmisionCaducidades> Emitir(DateOnly? dia = null) =>
        new EmisorCaducidadesInbound(
            new ConfiguracionQueryContextFalso(_configuraciones), _contratos, new EvidenciasQueryContextFalso(_evidencias, _confirmadas),
            _plantillasConsulta, _tipos, new ClavesDeBandejaFalsas(_bandeja), _bandeja, _unidad)
            .EmitirAsync(dia ?? Hoy, CancellationToken.None);

    private void Encender(ModoCadena modo)
    {
        var configuracion = ConfiguracionInboundTenant.PorOmision();
        configuracion.CambiarModo(CadenaInbound.DocumentoCaducado, modo, _usuario, AhoraUtc);
        _configuraciones.Add(configuracion);
    }

    private TipoDocumento Tipo(
        string nombre, AmbitoAplicacion ambito, GrupoTipoDocumento grupo,
        SensibilidadDocumental sensibilidad = SensibilidadDocumental.SinDatosPersonales)
    {
        var tipo = new TipoDocumento(nombre, 12, aplicaVencimientoAutomatico: true, orden: 1, ambito, sensibilidad: sensibilidad);
        tipo.EstablecerGrupo(grupo);
        _tipos.ListaTiposDocumento.Add(tipo);
        return tipo;
    }

    private RequisitoPlantilla Requisito(TipoDocumento tipo, ModoVigenciaRequisito modo, int? meses, int? tolerancia = null) =>
        _plantilla.AnadirRequisito(tipo, requisitoBase: null, new AtributosRequisito(
            OrigenRequisito.PropioTenant, modo, meses, tolerancia, true, null, DestinatarioRequisito.Todos, TiposContratacion.Todos, [],
            AmbitoDocumentoRequisito.GeneralTec));

    private void Dar(
        TipoDocumento tipo, DateOnly? venc = null, DateOnly? emision = null, ConclusionAptitud? conclusion = null,
        Guid? trabajador = null, ContratoAcceso? contrato = null, DateTime? subida = null, bool confirmada = true, Guid? origen = null)
    {
        _evidencias.Add(EvidenciaInbound.Registrar(
            new EvidenciaInbound.Procedencia((contrato ?? _contrato).Id, origen ?? _tenantContratista, Guid.NewGuid(), Guid.NewGuid()),
            tipo.Id, new EvidenciaInbound.Sujeto(trabajador, trabajador is null ? "Montajes Moncayo S.L." : "Pilar Sanjuán Aznar",
                trabajador is null ? null : "12345678Z"),
            emision ?? new DateOnly(2026, 1, 1), venc, soloConclusionAptitud: conclusion is not null, conclusion,
            new EvidenciaInbound.ArchivoCopiado($"{Guid.NewGuid():N}/copia.pdf", new string('a', 64)),
            _usuario, AhoraUtc, subida));
        if (trabajador is not null && confirmada)
            _confirmadas.Add(_evidencias[^1].Id);
    }

    private sealed class ConfiguracionQueryContextFalso(List<ConfiguracionInboundTenant> configuraciones) : IConfiguracionInboundQueryContext
    {
        public IQueryable<ConfiguracionInboundTenant> ConfiguracionesInboundTenant =>
            new TestAsyncQueryable<ConfiguracionInboundTenant>(configuraciones.AsQueryable());

        public IQueryable<CambioConfiguracionInbound> CambiosConfiguracionInbound =>
            new TestAsyncQueryable<CambioConfiguracionInbound>(new List<CambioConfiguracionInbound>().AsQueryable());
    }

    private sealed class EvidenciasQueryContextFalso(List<EvidenciaInbound> evidencias, HashSet<Guid>? confirmadas = null)
        : IEvidenciasInboundQueryContext
    {
        public ConfirmarLoteCaducidades EvidenciasDeTrabajadoresParaCaducidades(DateOnly dia) =>
            (ids, _) => Task.FromResult(ids.Intersect(confirmadas ?? throw new InvalidOperationException()).ToArray());

        public IQueryable<EvidenciaInbound> EvidenciasInbound => new TestAsyncQueryable<EvidenciaInbound>(evidencias.AsQueryable());
    }

    /// <summary>Las claves que la bandeja falsa ya tiene: lo mismo que lee el índice único de la real.</summary>
    private sealed class ClavesDeBandejaFalsas(BandejaSalidaFalsa bandeja) : IClavesDeBandejaSalida
    {
        public Task<IReadOnlySet<string>> YaRegistradasAsync(
            string tipo, IReadOnlyCollection<string> claves, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlySet<string>>(bandeja.Registrados
                .Where(r => r.Evento.Tipo == tipo && claves.Contains(r.Evento.ClaveIdempotencia))
                .Select(r => r.Evento.ClaveIdempotencia).ToHashSet());
    }
}
