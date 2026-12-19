using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using FluentAssertions;

namespace CaeManager.Application.Tests.Inbound;

public class MedicionSombraInboundTests
{
    private static readonly DateTime Ahora = new(2026, 12, 16, 10, 0, 0, DateTimeKind.Utc);
    private static readonly Guid Tce = Guid.NewGuid(), Tec = Guid.NewGuid(), Tipo = Guid.NewGuid(), Persona = Guid.NewGuid();

    [Fact]
    public void La_cobertura_total_incluye_los_veredictos_sin_huella_aunque_no_se_puedan_cotejar()
    {
        var fila = new CoberturaCapturaSombraInbound(Tipo, ViaVeredictoInbound.Manual, 100, 90, 10, 10, 10);
        fila.CoberturaPropuestasOcultas.Should().Be(0.10m);
        fila.CoberturaPropuestasOcultasConHuella.Should().Be(1m);
        var historica = new CoberturaCapturaSombraInbound(Tipo, ViaVeredictoInbound.Lote, 10, 10, 0, 0, 0);
        historica.CoberturaObservaciones.Should().Be(0m);
        historica.CoberturaObservacionesConHuella.Should().BeNull();
        historica.SinObservacionPrevia.Should().Be(0);
    }

    private static ObservacionValidacionInbound Propuesta(PropuestaValidacionInbound valor = PropuestaValidacionInbound.Validar) =>
        new(Tce, new(Guid.NewGuid(), Tec, Guid.NewGuid(), new string('a', 64), Tipo, new DateOnly(2026, 12, 1), null),
            new("reglas-1"), Ahora.AddMinutes(-1), valor, true);

    private static VeredictoInbound Decision(ObservacionValidacionInbound o, CausaRechazoEvidenciaInbound? causa = null,
        bool materializar = true, ViaVeredictoInbound via = ViaVeredictoInbound.Manual, string? criterio = null)
    {
        var v = causa is { } c
            ? VeredictoInbound.Rechazar(o.Original, via, c, "Falta la firma", Persona, Ahora, criterio)
            : VeredictoInbound.Validar(o.Original, via, Persona, Ahora, criterio);
        typeof(EntidadConTenant).GetProperty(nameof(EntidadConTenant.TenantId))!.SetValue(v, o.TenantTceId);
        if (materializar)
            v.Materializar(Guid.NewGuid(), Ahora.AddMinutes(1));
        return v;
    }

    [Fact]
    public void La_lectura_de_una_version_oficial_se_mide_con_el_veredicto_real_sin_exponer_identificadores_fiscales()
    {
        var original = Propuesta().Original;
        var verificacion = new VerificacionDocumentoOficial(original.DocumentoOrigenId, PerfilDocumentoOficial.Rlc,
            NivelConfianzaDocumental.FirmaValida, "reservado", "B12345678", "Empresa de prueba", original.FechaEmision,
            "2026-12", ResultadoCotejoDocumentoOficial.Coincide, DecisionValidacionOficial.RevisionRequerida,
            "Revisar", [1, 2, 3]);
        typeof(EntidadConTenant).GetProperty(nameof(EntidadConTenant.TenantId))!.SetValue(verificacion, Tec);
        var lectura = LecturaOficialSombra.Desde(verificacion)!;
        lectura.ToString().Should().NotContain("B12345678").And.NotContain("reservado");
        original = original with { HuellaOriginalSha256 = lectura.HuellaSha256 };
        var (fila, motivo) = CotejoOficialSombraInbound.Comparar(Tce, original, PerfilDocumentoOficial.Rlc,
            lectura with { AnalizadaEnUtc = Ahora.AddHours(-2) }, Ahora.AddMinutes(-1), "v1", true, original.FechaEmision);
        motivo.Should().Be(MotivoCotejoSombra.Coincidencia);
        fila.OcultaAlGestorCae.Should().BeTrue();
        fila.Metodo.Modelo.Should().BeNull();
        var r = MedicionSombraInbound.Calcular(Tce, [fila],
            [Decision(fila, CausaRechazoEvidenciaInbound.Incompleto, criterio: "Rlc/2026-12/v1")]).Single();
        r.AprobacionesIncompletas.Should().Be(1);
        r.PrecisionAprobaciones.Should().Be(0);
    }

    [Theory]
    [InlineData("sin lectura")]
    [InlineData("huella")]
    [InlineData("Tenant TEC")]
    [InlineData("otro original")]
    [InlineData("futuro")]
    [InlineData("perfil")]
    [InlineData("firma")]
    [InlineData("sin CIF")]
    [InlineData("periodo")]
    [InlineData("sin periodo exigido")]
    [InlineData("fecha")]
    [InlineData("vencido")]
    [InlineData("criterio")]
    public void El_cotejo_incierto_se_abstiene_sin_proponer_rechazo(string caso)
    {
        var original = Propuesta().Original;
        var lectura = new LecturaOficialSombra(Tec, original.DocumentoOrigenId, original.HuellaOriginalSha256!,
            PerfilDocumentoOficial.Rnt, Ahora.AddHours(-1), NivelConfianzaDocumental.FirmaValida,
            ResultadoCotejoDocumentoOficial.Coincide, original.FechaEmision, "2026-12");
        var senales = caso switch
        {
            "sin lectura" => null,
            "huella" => lectura with { HuellaSha256 = new string('b', 64) },
            "Tenant TEC" => lectura with { TenantTecId = Guid.NewGuid() },
            "otro original" => lectura with { DocumentoId = Guid.NewGuid() },
            "futuro" => lectura with { AnalizadaEnUtc = Ahora.AddDays(1) },
            "perfil" => lectura with { Perfil = PerfilDocumentoOficial.Rlc },
            "firma" => lectura with { Confianza = NivelConfianzaDocumental.FirmaValidaSinRevocacion },
            "sin CIF" => lectura with { Cotejo = ResultadoCotejoDocumentoOficial.ParserSinDatos },
            "periodo" => lectura with { Periodo = "2026-11" },
            "fecha" => lectura with { Emision = null },
            _ => lectura
        };
        if (caso == "vencido")
            original = original with { FechaVencimiento = original.FechaEmision.AddDays(2) };
        var (fila, motivo) = CotejoOficialSombraInbound.Comparar(Tce, original, PerfilDocumentoOficial.Rnt,
            senales, Ahora, "v1", caso != "criterio", caso == "sin periodo exigido" ? null : original.FechaEmision);
        fila.Propuesta.Should().Be(PropuestaValidacionInbound.Abstenerse);
        fila.Motivo.Should().Be(motivo);
        motivo.Should().NotBe(MotivoCotejoSombra.Coincidencia);
    }

    [Fact]
    public void Los_reintentos_pertenecen_al_primer_mes_y_una_contradiccion_no_inflara_el_siguiente()
    {
        var inicio = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        var primera = Propuesta() with { PropuestaEnUtc = inicio.AddMinutes(-1) };
        var segunda = primera with { PropuestaEnUtc = inicio };
        var cambio = segunda with { Propuesta = PropuestaValidacionInbound.Rechazar };
        var corte = Ahora.AddMinutes(1);
        var finales = new[] { Decision(primera) };
        var noviembre = MedicionSombraInbound.CalcularPeriodo(Tce, [segunda, primera], finales, inicio.AddMonths(-1), inicio, corte).Single();
        noviembre.AprobacionesConfirmadas.Should().Be(1);
        var contradictoria = MedicionSombraInbound.CalcularPeriodo(Tce, [cambio, primera], finales, inicio.AddMonths(-1), inicio, corte).Single();
        contradictoria.NoComparables.Should().Be(1);
        MedicionSombraInbound.CalcularPeriodo(Tce, [primera, cambio], finales, inicio, Ahora, corte).Should().BeEmpty();
        var posterior = cambio with { PropuestaEnUtc = corte.AddSeconds(1) };
        MedicionSombraInbound.CalcularPeriodo(Tce, [primera, posterior], finales, inicio.AddMonths(-1), inicio, corte)
            .Single().AprobacionesConfirmadas.Should().Be(1);
    }

    [Fact]
    public void La_cohorte_se_cierra_por_propuesta_y_el_corte_no_anticipa_la_materializacion()
    {
        var inicio = Ahora.AddMinutes(-1);
        var fila = Propuesta();
        var fuera = Propuesta() with { PropuestaEnUtc = Ahora };
        var finales = new[] { Decision(fila) };
        var provisional = MedicionSombraInbound.CalcularPeriodo(Tce, [fila, fuera], finales, inicio, Ahora, Ahora).Single();
        provisional.Observaciones.Should().Be(1);
        provisional.SinVeredictoDefinitivo.Should().Be(1);
        provisional.PrecisionAprobaciones.Should().BeNull();
        var cerrado = MedicionSombraInbound.CalcularPeriodo(Tce, [fila, fuera], finales, inicio, Ahora, Ahora.AddMinutes(1)).Single();
        cerrado.AprobacionesConfirmadas.Should().Be(1);
        cerrado.SinVeredictoDefinitivo.Should().Be(0);
    }

    [Fact]
    public void Una_exposicion_anterior_al_mes_sigue_invalidando_la_revision_a_ciegas()
    {
        var fila = Propuesta();
        var visible = Propuesta() with { OcultaAlGestorCae = false, PropuestaEnUtc = Ahora.AddDays(-10) };
        var r = MedicionSombraInbound.CalcularPeriodo(Tce, [fila, visible], [Decision(fila)],
            Ahora.AddDays(-1), Ahora, Ahora.AddHours(1)).Single();
        r.NoComparables.Should().Be(1);
        r.NoComparablesPorMotivo.Should().ContainSingle().Which.Key.Should().Be(MotivoExclusionSombra.ExposicionPrevia);
        r.OriginalesDistintosConAprobacionEvaluada.Should().Be(0);
        r.ProporcionOriginalesSinDiscrepancias.Should().BeNull();
    }

    [Fact]
    public void Las_decisiones_de_varios_contratos_sobre_el_mismo_PDF_no_son_originales_independientes()
    {
        var a = Propuesta();
        var b = a with { Original = a.Original with { ContratoAccesoId = Guid.NewGuid() } };
        var r = MedicionSombraInbound.Calcular(Tce, [a, b], [Decision(a), Decision(b)]).Single();
        r.AprobacionesEvaluadas.Should().Be(2);
        r.OriginalesDistintosConAprobacionEvaluada.Should().Be(1);
        r.ProporcionOriginalesSinDiscrepancias.Should().Be(1m);
        r.OriginalesConDecisionesMixtas.Should().Be(0);
    }

    [Fact]
    public void Las_repeticiones_de_un_PDF_no_ocultan_discrepancias_en_otros_originales()
    {
        var a = Propuesta();
        var repetidas = Enumerable.Range(0, 8)
            .Select(_ => a with { Original = a.Original with { ContratoAccesoId = Guid.NewGuid() } }).ToArray();
        var b = a with { Original = a.Original with { DocumentoOrigenId = Guid.NewGuid(), HuellaOriginalSha256 = new string('b', 64) } };
        var c = a with { Original = a.Original with { DocumentoOrigenId = Guid.NewGuid(), HuellaOriginalSha256 = new string('c', 64) } };
        var d = a with { Original = a.Original with { DocumentoOrigenId = Guid.NewGuid(), HuellaOriginalSha256 = new string('d', 64) } };
        var decisiones = repetidas.Select(o => Decision(o)).Append(Decision(a, CausaRechazoEvidenciaInbound.Incompleto))
            .Append(Decision(b)).Append(Decision(c, CausaRechazoEvidenciaInbound.FaltaFirmaOSello));
        var r = MedicionSombraInbound.Calcular(Tce, [a, .. repetidas, b, c, d], decisiones).Single();

        r.SinVeredictoDefinitivo.Should().Be(1);
        r.AprobacionesConfirmadas.Should().Be(9);
        r.AprobacionesEvaluadas.Should().Be(11);
        r.OriginalesDistintosConAprobacionEvaluada.Should().Be(3);
        r.OriginalesConAprobacionesConfirmadasSinDiscrepancias.Should().Be(1);
        r.OriginalesConDecisionesMixtas.Should().Be(1);
        r.ProporcionOriginalesSinDiscrepancias.Should().Be(1m / 3m);
    }

    [Theory]
    [InlineData(20, 50, 30)]
    [InlineData(100, 0, 0)]
    public void La_precision_se_mide_sobre_las_aprobaciones_propuestas(int correctas, int rechazadas, int incompletas)
    {
        var filas = Enumerable.Range(0, 100).Select(_ => Propuesta()).ToArray();
        var finales = filas.Select((o, i) => Decision(o, i < correctas ? null :
            i < correctas + rechazadas ? CausaRechazoEvidenciaInbound.FaltaFirmaOSello : CausaRechazoEvidenciaInbound.Incompleto));

        var r = MedicionSombraInbound.Calcular(Tce, filas, finales).Single();

        r.PrecisionAprobaciones.Should().Be(correctas / 100m);
        r.AprobacionesRechazadas.Should().Be(rechazadas);
        r.AprobacionesIncompletas.Should().Be(incompletas);
        r.CausasDeAprobacionesNoConfirmadas.Values.Sum().Should().Be(rechazadas + incompletas);
        r.CausasDeAprobacionesNoConfirmadas.GetValueOrDefault(CausaRechazoEvidenciaInbound.FaltaFirmaOSello).Should().Be(rechazadas);
        r.CausasDeAprobacionesNoConfirmadas.GetValueOrDefault(CausaRechazoEvidenciaInbound.Incompleto).Should().Be(incompletas);
        r.AprobacionesEvaluadas.Should().Be(100);
        r.Cobertura.Should().Be(1m);
    }

    [Fact]
    public void El_seguimiento_igual_no_premia_las_decisiones_rapidas_ni_incorpora_las_tardias()
    {
        var plazo = TimeSpan.FromMinutes(2);
        // El PDF aparece en ambos periodos antes de que su primera propuesta sea exportable.
        var anterior = Propuesta() with { PropuestaEnUtc = Ahora.AddSeconds(-150) };
        var actual = Propuesta();
        var temprana = Propuesta() with { PropuestaEnUtc = actual.PropuestaEnUtc.AddTicks(1) };
        var tardia = Propuesta();
        var abstencion = Propuesta(PropuestaValidacionInbound.Abstenerse);
        var decidir = MedicionSombraInbound.Proyectar.Compile();
        var limite = Ahora.AddMinutes(1);
        var serie = MedicionSombraInbound.CompararProyecciones(Tce,
            [anterior, anterior with { PropuestaEnUtc = Ahora, Propuesta = PropuestaValidacionInbound.Rechazar },
                actual, temprana, tardia, abstencion],
            [decidir(Decision(anterior)) with { RegistradoEnUtc = anterior.PropuestaEnUtc.AddMinutes(1),
                MaterializadoEnUtc = anterior.PropuestaEnUtc + plazo },
                decidir(Decision(actual)) with { RegistradoEnUtc = Ahora.AddSeconds(-45) }, decidir(Decision(temprana)),
                decidir(Decision(tardia)) with { MaterializadoEnUtc = limite.AddTicks(1) }],
            Ahora.AddDays(-31), actual.PropuestaEnUtc, Ahora, limite, plazo).Single();
        serie.Anterior!.AprobacionesConfirmadas.Should().Be(1);
        serie.Actual!.Seguimiento.Should().Be(plazo);
        serie.Actual.SinSeguimientoCompleto.Should().Be(1);
        serie.Actual.Observaciones.Should().Be(3);
        serie.Actual.AbstencionesAlCotejar.Should().Be(1);
        serie.Actual.AprobacionesConfirmadas.Should().Be(1);
        serie.Actual.AprobacionesSinVeredictoDefinitivo.Should().Be(1);
        serie.OriginalesEvaluadosEnAmbosPeriodos.Should().Be(1);
        serie.VariacionCoberturaRevision.Should().Be(-0.5m);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 0)]
    public void La_contradiccion_se_cuenta_aparte_hasta_el_ultimo_tick_inclusivo(int ticks, int contradicciones)
    {
        var fila = Propuesta();
        var otra = fila with { PropuestaEnUtc = Ahora.AddMinutes(1).AddTicks(ticks), Propuesta = PropuestaValidacionInbound.Rechazar };
        var decision = MedicionSombraInbound.Proyectar.Compile()(Decision(fila));
        var r = MedicionSombraInbound.CompararProyecciones(Tce, [otra, fila], [decision],
            Ahora.AddDays(-2), Ahora.AddDays(-1), Ahora, Ahora.AddDays(1), TimeSpan.FromMinutes(2)).Single().Actual!;
        r.CasosConAprobacionContradictoria.Should().Be(contradicciones);
        r.NoComparables.Should().Be(contradicciones);
        r.AprobacionesPropuestas.Should().Be(1 - contradicciones);
        r.AprobacionesConfirmadas.Should().Be(1 - contradicciones);
    }

    [Fact]
    public void La_ventana_se_aplica_al_veredicto_materializado_incluso_si_el_corte_global_es_posterior()
    {
        var fila = Propuesta();
        var decision = MedicionSombraInbound.Proyectar.Compile()(Decision(fila));
        var comparar = (TimeSpan plazo) => MedicionSombraInbound.CompararProyecciones(Tce, [fila], [decision],
            Ahora.AddDays(-2), Ahora.AddDays(-1), Ahora, Ahora.AddDays(1), plazo).Single().Actual!;
        comparar(TimeSpan.FromMinutes(2) - TimeSpan.FromTicks(1)).SinVeredictoDefinitivo.Should().Be(1);
        comparar(TimeSpan.FromMinutes(2)).AprobacionesConfirmadas.Should().Be(1);
        comparar(TimeSpan.MaxValue).SinSeguimientoCompleto.Should().Be(1);
        var invalido = () => comparar(TimeSpan.Zero);
        invalido.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Theory]
    [InlineData("Rnt")]
    [InlineData("Rlc")]
    public void Compara_meses_exigidos_consecutivos_sin_cambiar_el_metodo_del_original(string perfil)
    {
        var huella = new string('A', 64);
        var mes = new DateOnly(2026, 12, 1);
        var primera = Propuesta() with
        {
            PropuestaEnUtc = Ahora.AddDays(-31),
            Metodo = new($"experimental-sello-2/{perfil}/2026-12/{huella}")
        };
        var siguiente = Propuesta() with { Metodo = new($"experimental-sello-2/{perfil}/2027-01/{huella}") };
        var distinto = Propuesta() with { Metodo = new($"experimental-sello-2/{perfil}/2027-01/{new string('B', 64)}") };
        var emisor = Propuesta() with { Metodo = new($"emisor-confirmado-2/{perfil}/2027-01/{huella}") };
        var sinPeriodo = Propuesta() with { Metodo = new($"experimental-sello-2/{perfil}/sin-mes/{huella}") };
        var otroMes = Propuesta() with { Metodo = primera.Metodo };
        var decidir = MedicionSombraInbound.Proyectar.Compile();
        IReadOnlyList<ComparacionSombraInbound> Comparar(DateOnly? inicio) =>
            MedicionSombraInbound.CompararProyecciones(Tce,
                [primera, siguiente, distinto, emisor, sinPeriodo, otroMes],
                [decidir(Decision(primera, criterio: $"{perfil}/2026-12/{huella}")),
                    decidir(Decision(siguiente, CausaRechazoEvidenciaInbound.Incompleto, criterio: $"{perfil}/2027-01/{huella}"))],
                Ahora.AddDays(-32), Ahora.AddHours(-1), Ahora, Ahora.AddDays(40), TimeSpan.FromDays(32), inicio);

        var series = Comparar(mes);
        series.Should().HaveCount(3);
        var par = series.Single(s => s.Anterior is not null);
        par.PrimeraLiquidacion.Should().Be(mes);
        par.Anterior!.Metodo.Should().Be(primera.Metodo);
        par.Actual!.Metodo.Should().Be(siguiente.Metodo);
        par.Actual.Observaciones.Should().Be(1);
        par.VariacionPrecisionAprobaciones.Should().Be(-1m);
        par.OriginalesEvaluadosEnAmbosPeriodos.Should().Be(1);
        series.Where(s => s.Anterior is null).Should().OnlyContain(s => s.VariacionPrecisionAprobaciones == null);
        Comparar(null).Should().HaveCount(5).And.OnlyContain(s => s.PrimeraLiquidacion == null);
        var invalido = () => Comparar(mes.AddDays(1));
        invalido.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void Una_exposicion_fuera_del_mes_solicitado_sigue_invalidando_el_cotejo_ciego()
    {
        var huella = new string('A', 64);
        var propuesta = Propuesta() with { Metodo = new($"experimental-sello-2/Rlc/2026-11/{huella}") };
        var expuesta = propuesta with
        {
            OcultaAlGestorCae = false,
            Metodo = new($"experimental-sello-2/Rlc/2026-08/{huella}"),
            PropuestaEnUtc = Ahora.AddMonths(-3)
        };
        var resultado = MedicionSombraInbound.CompararProyecciones(Tce, [expuesta, propuesta],
            [MedicionSombraInbound.Proyectar.Compile()(Decision(propuesta))],
            Ahora.AddDays(-32), Ahora.AddDays(-1), Ahora, Ahora.AddDays(1), TimeSpan.FromDays(1), new DateOnly(2026, 10, 1));
        var mes = resultado.Single().Actual!;
        mes.NoComparables.Should().Be(1);
        mes.PrecisionAprobaciones.Should().BeNull();
    }

    [Fact]
    public void La_comparacion_distingue_los_PDF_repetidos_los_reintentos_y_los_cambios_de_metodo()
    {
        var anterior = Propuesta() with { PropuestaEnUtc = Ahora.AddDays(-31) };
        var repetida = Propuesta();
        var nueva = Propuesta();
        nueva = nueva with { Original = nueva.Original with { HuellaOriginalSha256 = new string('b', 64) } };
        var pendiente = Propuesta();
        var otroMetodo = Propuesta() with { Metodo = new("reglas-2") };
        var decidir = MedicionSombraInbound.Proyectar.Compile();
        var filas = MedicionSombraInbound.CompararProyecciones(Tce,
            [anterior, anterior with { PropuestaEnUtc = Ahora.AddSeconds(-1) }, repetida, nueva, pendiente, otroMetodo],
            [decidir(Decision(anterior)), decidir(Decision(repetida, CausaRechazoEvidenciaInbound.Incompleto)),
                decidir(Decision(nueva)), decidir(Decision(otroMetodo))],
            Ahora.AddDays(-32), repetida.PropuestaEnUtc, Ahora, Ahora.AddMinutes(1));
        filas.Should().HaveCount(2);
        var serie = filas.Single(f => f.Metodo == anterior.Metodo);
        serie.Anterior!.Observaciones.Should().Be(1);
        serie.Actual!.Observaciones.Should().Be(3);
        serie.Actual.AprobacionesSinVeredictoDefinitivo.Should().Be(1);
        serie.OriginalesEvaluadosEnAmbosPeriodos.Should().Be(1);
        serie.OriginalesNuevosConAprobacionEvaluada.Should().Be(1);
        serie.VariacionPrecisionAprobaciones.Should().Be(-0.5m);
        serie.VariacionCoberturaRevision.Should().Be(2m / 3 - 1);
        var sinBase = filas.Single(f => f.Metodo == otroMetodo.Metodo);
        sinBase.Anterior.Should().BeNull();
        sinBase.VariacionPrecisionAprobaciones.Should().BeNull();
        sinBase.VariacionCoberturaRevision.Should().BeNull();
    }

    [Fact]
    public void El_tiempo_hasta_el_veredicto_excluye_la_ventana_los_pendientes_y_las_abstenciones()
    {
        var propuestas = Enumerable.Range(1, 10).Select(i => Propuesta() with { PropuestaEnUtc = Ahora.AddMinutes(-i) }).ToArray();
        var abstencion = Propuesta(PropuestaValidacionInbound.Abstenerse) with { PropuestaEnUtc = Ahora.AddDays(-2) };
        var fila = MedicionSombraInbound.Calcular(Tce, [.. propuestas, abstencion, Propuesta()],
            propuestas.Append(abstencion).Select(o => Decision(o))).Single();
        fila.Comparables.Should().Be(10);
        fila.MedianaHastaVeredicto.Should().Be(TimeSpan.FromMinutes(5.5));
        fila.Percentil90HastaVeredicto.Should().Be(TimeSpan.FromMinutes(9));
        var sinDecision = MedicionSombraInbound.Calcular(Tce, propuestas, []).Single();
        sinDecision.MedianaHastaVeredicto.Should().BeNull();
        sinDecision.Percentil90HastaVeredicto.Should().BeNull();
    }

    [Fact]
    public void Ochenta_discrepancias_entre_cien_propuestas_de_validar_dejan_un_veinte_por_ciento_de_precision()
    {
        var propuestas = Enumerable.Range(0, 100).Select(_ => Propuesta()).ToArray();
        var decisiones = propuestas.Select((p, i) => Decision(p, i switch
        {
            < 20 => null,
            < 60 => CausaRechazoEvidenciaInbound.FaltaFirmaOSello,
            _ => CausaRechazoEvidenciaInbound.Incompleto
        }));
        var resultado = MedicionSombraInbound.Calcular(Tce, propuestas, decisiones).Single();

        resultado.CoberturaRevisionAprobaciones.Should().Be(1m);
        resultado.PrecisionAprobaciones.Should().Be(0.20m);
        var manual = resultado.RevisionPorVia[ViaVeredictoInbound.Manual];
        manual.Should().Be(new RevisionHumanaSombra(100, 0, 20, 20, 40, 40));
        manual.PrecisionAprobaciones.Should().Be(0.20m);
        manual.FraccionValidacionesAnticipadas.Should().Be(1m);
        resultado.RevisionPorVia.Should().NotContainKey(ViaVeredictoInbound.Lote);
    }

    [Fact]
    public void Veinte_aciertos_y_ochenta_pendientes_no_representan_cien_revisiones()
    {
        var propuestas = Enumerable.Range(0, 100).Select(_ => Propuesta()).ToArray();
        var resultado = MedicionSombraInbound.Calcular(Tce, propuestas.Concat(propuestas),
            propuestas.Take(20).Select(p => Decision(p))).Single();

        resultado.AprobacionesPropuestas.Should().Be(100);
        resultado.AprobacionesSinVeredictoDefinitivo.Should().Be(80);
        resultado.AprobacionesEvaluadas.Should().Be(20);
        resultado.PrecisionAprobaciones.Should().Be(1m);
        resultado.CoberturaRevisionAprobaciones.Should().Be(0.20m);
        resultado.PrecisionRechazos.Should().BeNull();
        resultado.PrecisionIncompletos.Should().BeNull();
    }

    [Fact]
    public void La_precision_del_lote_no_oculta_discrepancias_manuales_ni_abstenciones()
    {
        var aprobacion = Propuesta();
        var incompleta = Propuesta();
        var abstencion = Propuesta(PropuestaValidacionInbound.Abstenerse);
        var lote = Propuesta();
        var pendiente = Propuesta();
        var resultado = MedicionSombraInbound.Calcular(Tce,
            [aprobacion, incompleta, abstencion, lote, pendiente],
            [Decision(aprobacion), Decision(incompleta, CausaRechazoEvidenciaInbound.Incompleto),
             Decision(abstencion), Decision(lote, via: ViaVeredictoInbound.Lote)]).Single();

        var manual = resultado.RevisionPorVia[ViaVeredictoInbound.Manual];
        manual.Should().Be(new RevisionHumanaSombra(3, 1, 2, 1, 0, 1));
        manual.PrecisionAprobaciones.Should().Be(0.5m);
        manual.FraccionValidacionesAnticipadas.Should().Be(0.5m);
        resultado.RevisionPorVia[ViaVeredictoInbound.Lote].PrecisionAprobaciones.Should().Be(1m);
        resultado.RevisionPorVia.Values.Sum(v => v.Decisiones).Should().Be(resultado.Comparables + resultado.Abstenciones);
        resultado.SinVeredictoDefinitivo.Should().Be(1);
    }

    [Fact]
    public void Mide_las_nueve_combinaciones_sin_mezclar_rechazo_e_incompleto()
    {
        var casos = new[] { PropuestaValidacionInbound.Validar, PropuestaValidacionInbound.Rechazar, PropuestaValidacionInbound.Incompleto }
            .SelectMany(p => Enumerable.Range(0, 3).Select(_ => Propuesta(p))).ToArray();
        var decisiones = casos.Select((o, i) => Decision(o, (i % 3) switch
        {
            0 => null,
            1 => CausaRechazoEvidenciaInbound.FaltaFirmaOSello,
            _ => CausaRechazoEvidenciaInbound.Incompleto
        }));
        var tardia = Propuesta() with { PropuestaEnUtc = Ahora };
        var ambigua = Propuesta();
        var r = MedicionSombraInbound.Calcular(Tce, [.. casos, tardia, ambigua,
            ambigua with { Propuesta = PropuestaValidacionInbound.Rechazar }], decisiones.Append(Decision(tardia))).Single();

        r.Comparables.Should().Be(9);
        r.NoComparables.Should().Be(2);
        r.Coincidencias.Should().Be(3);
        r.AprobacionesNoComparables.Should().Be(1);
        r.CoberturaRevisionAprobaciones.Should().Be(0.75m);
        r.RechazosMarcadosIncompletos.Should().Be(1);
        r.IncompletosRechazados.Should().Be(1);
        r.RechazosDeValidados.Should().Be(1);
        r.IncompletosValidados.Should().Be(1);
        r.PrecisionRechazos.Should().Be(1m / 3);
        r.PrecisionIncompletos.Should().Be(1m / 3);
        (r.RechazosEvaluados + r.IncompletosEvaluados + r.AprobacionesEvaluadas).Should().Be(r.Comparables);
    }

    [Fact]
    public void Los_motivos_cuentan_una_vez_por_original_incluso_sin_veredicto_y_sin_elegir_entre_reintentos()
    {
        var a = Propuesta(PropuestaValidacionInbound.Abstenerse) with { Motivo = MotivoCotejoSombra.SinLectura };
        var b = Propuesta(PropuestaValidacionInbound.Abstenerse) with { Motivo = MotivoCotejoSombra.FirmaInsuficiente };
        var c = Propuesta(PropuestaValidacionInbound.Abstenerse);
        var d = Propuesta(PropuestaValidacionInbound.Abstenerse) with { Motivo = MotivoCotejoSombra.SinLectura };
        var r = MedicionSombraInbound.Calcular(Tce,
            [a, a, b, b with { Motivo = MotivoCotejoSombra.SinLectura }, c, d, d with { Propuesta = PropuestaValidacionInbound.Validar }],
            [Decision(b)]).Single();

        r.AbstencionesAlCotejar.Should().Be(3);
        r.AbstencionesPorMotivo.Should().ContainSingle().And.ContainKey(MotivoCotejoSombra.SinLectura);
        r.AbstencionesSinMotivoUnico.Should().Be(2);
        r.Abstenciones.Should().Be(1);
        r.PrecisionAprobaciones.Should().BeNull();
    }

    [Fact]
    public void Ni_los_rechazos_acertados_ni_las_abstenciones_inflan_la_precision()
    {
        var a = Propuesta(PropuestaValidacionInbound.Rechazar);
        var b = Propuesta(PropuestaValidacionInbound.Incompleto);
        var c = Propuesta(PropuestaValidacionInbound.Abstenerse);
        var d = Propuesta(PropuestaValidacionInbound.Rechazar);
        var r = MedicionSombraInbound.Calcular(Tce, [a, b, c, d],
            [Decision(a, CausaRechazoEvidenciaInbound.FaltaFirmaOSello), Decision(b), Decision(c), Decision(d)]).Single();

        r.PrecisionAprobaciones.Should().BeNull();
        r.Abstenciones.Should().Be(1);
        r.RechazosDeValidados.Should().Be(1);
        r.IncompletosValidados.Should().Be(1);
        r.Concordancia.Should().Be(1m / 3);
        r.Cobertura.Should().Be(0.75m);
    }

    [Fact]
    public void El_veredicto_de_otra_version_fecha_contrato_tipo_o_Tenant_no_resuelve_la_propuesta()
    {
        var a = Propuesta();
        var o = a.Original;
        var otro = a with { TenantTceId = Guid.NewGuid() };
        VeredictoInbound Para(VeredictoInbound.Objeto original) => Decision(a with { Original = original });
        var r = MedicionSombraInbound.Calcular(Tce, [a, otro],
        [
            Decision(otro), Para(o with { TenantOrigenId = Guid.NewGuid() }),
            Para(o with { DocumentoOrigenId = Guid.NewGuid() }), Para(o with { TipoDocumentoId = Guid.NewGuid() }),
            Para(o with { ContratoAccesoId = Guid.NewGuid() }), Para(o with { HuellaOriginalSha256 = new string('b', 64) }),
            Para(o with { FechaEmision = o.FechaEmision.AddDays(-1) }), Para(o with { FechaVencimiento = o.FechaEmision }),
        ]).Single();

        r.Observaciones.Should().Be(1);
        r.SinVeredictoDefinitivo.Should().Be(1);
        r.Concordancia.Should().BeNull();
    }

    [Fact]
    public void Solo_cuenta_el_veredicto_materializado_una_vez_incluso_en_lote()
    {
        var a = Propuesta();
        var b = Propuesta();
        var deshecho = Decision(a, materializar: false);
        deshecho.Deshacer(Persona, Ahora.AddSeconds(1));
        var descartado = Decision(b, materializar: false);
        descartado.Descartar(Ahora.AddMinutes(1));
        var final = Decision(a, via: ViaVeredictoInbound.Lote);
        var r = MedicionSombraInbound.Calcular(Tce, [a, a, b],
            [deshecho, descartado, final, final, Decision(b, materializar: false)]).Single();

        r.Observaciones.Should().Be(2);
        r.AprobacionesConfirmadas.Should().Be(1);
        r.SinVeredictoDefinitivo.Should().Be(1);
        r.Cobertura.Should().Be(0.5m);
    }

    [Fact]
    public void Las_propuestas_tardias_ambiguas_o_sin_huella_no_aportan_aciertos()
    {
        var a = Propuesta() with { PropuestaEnUtc = Ahora };
        var b = Propuesta();
        var c = Propuesta();
        var d = Propuesta();
        d = d with { Original = d.Original with { HuellaOriginalSha256 = null } };
        var r = MedicionSombraInbound.Calcular(Tce,
            [a, b, b with { Propuesta = PropuestaValidacionInbound.Rechazar }, c, d],
            [Decision(a), Decision(b), Decision(c), Decision(c), Decision(d)]).Single();

        r.NoComparables.Should().Be(4);
        r.NoComparablesPorMotivo.Should().BeEquivalentTo(new Dictionary<MotivoExclusionSombra, int>
        {
            [MotivoExclusionSombra.PropuestaTardia] = 1,
            [MotivoExclusionSombra.PropuestasContradictorias] = 1,
            [MotivoExclusionSombra.VariosVeredictos] = 1,
            [MotivoExclusionSombra.PropuestaInvalida] = 1
        });
        r.Comparables.Should().Be(0);
        r.PrecisionAprobaciones.Should().BeNull();
    }

    [Fact]
    public void Las_exclusiones_cuentan_una_causa_por_caso_sin_confundirlas_con_pendientes()
    {
        var fila = Propuesta();
        var visible = fila with { OcultaAlGestorCae = false };
        var otra = Propuesta();
        var pendiente = Propuesta();
        var desconocida = MedicionSombraInbound.Proyectar.Compile()(Decision(fila)) with { Via = (ViaVeredictoInbound)999 };
        var segunda = desconocida with { Id = Guid.NewGuid(), Original = otra.Original };
        var resultado = MedicionSombraInbound.CalcularProyecciones(Tce, [fila, visible, otra, pendiente],
            [desconocida, segunda], Ahora.AddHours(-1), Ahora, Ahora.AddHours(1)).Single(r => r.OcultaAlGestorCae);

        resultado.SinVeredictoDefinitivo.Should().Be(1);
        resultado.NoComparables.Should().Be(2);
        resultado.NoComparablesPorMotivo.Should().ContainSingle().Which.Value.Should().Be(2);
        resultado.NoComparablesPorMotivo[MotivoExclusionSombra.ViaDesconocida].Should().Be(2);
        resultado.AprobacionesNoComparables.Should().Be(2);
        resultado.PrecisionAprobaciones.Should().BeNull();
    }

    [Fact]
    public void Sin_criterio_al_decidir_una_sola_apertura_oficial_no_acredita_el_mes_ni_las_reglas()
    {
        var fila = Propuesta() with { Metodo = new($"experimental-sello-2/Rnt/2026-11/{new string('A', 64)}") };
        var resultado = MedicionSombraInbound.Calcular(Tce, [fila], [Decision(fila)]).Single();
        resultado.NoComparablesPorMotivo.Should().ContainKey(MotivoExclusionSombra.CriterioOficialAmbiguo);
        resultado.AprobacionesConfirmadas.Should().Be(0);
    }

    [Theory]
    [InlineData("2026-12", 'A')]
    [InlineData("2026-11", 'B')]
    public void Una_decision_no_acredita_dos_criterios_oficiales_distintos(string mes, char criterio)
    {
        var a = Propuesta() with { Metodo = new($"experimental-sello-2/Rnt/2026-11/{new string('A', 64)}") };
        var b = a with
        {
            Metodo = new($"experimental-sello-2/Rnt/{mes}/{new string(criterio, 64)}"),
            PropuestaEnUtc = a.PropuestaEnUtc.AddSeconds(1)
        };
        var grupos = MedicionSombraInbound.Calcular(Tce, [a, b], [Decision(a, criterio: $"Rnt/2026-11/{new string('A', 64)}")]);
        grupos.Should().HaveCount(2);
        grupos.Should().OnlyContain(g => g.AprobacionesConfirmadas == 0 && g.NoComparablesPorMotivo.Count == 1);
    }

    [Fact]
    public void Separa_el_tipo_la_muestra_ciega_y_las_versiones_del_metodo()
    {
        var a = Propuesta();
        var ia = new MetodoValidacionInbound("reglas-1", "modelo-1", "prompt-1");
        ObservacionValidacionInbound[] filas =
        [
            a, a with { OcultaAlGestorCae = false, Original = a.Original with { HuellaOriginalSha256 = new string('b', 64) } },
            a with { Metodo = ia },
            a with { Metodo = ia with { VersionPrompt = "prompt-2" } },
            a with { Metodo = ia with { Modelo = "modelo-2" } },
            a with { Metodo = new("reglas-2") },
            a with { Original = a.Original with { TipoDocumentoId = Guid.NewGuid() } },
        ];
        var grupos = MedicionSombraInbound.Calcular(Tce, filas, [Decision(a), Decision(filas[1])]);

        grupos.Should().HaveCount(7);
        grupos.Count(g => g.AprobacionesConfirmadas == 1).Should().Be(6);
        grupos.Count(g => !g.OcultaAlGestorCae).Should().Be(1);
    }

    [Theory]
    [InlineData(-1, true)]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public void La_propuesta_visible_sobre_el_mismo_PDF_en_otro_Centro_contamina_solo_las_decisiones_posteriores(
        int segundos, bool expuesta)
    {
        var ciega = Propuesta();
        var visible = Propuesta() with
        {
            OcultaAlGestorCae = false,
            Metodo = new("reglas-2"),
            PropuestaEnUtc = Ahora.AddSeconds(segundos),
        };
        var r = MedicionSombraInbound.Calcular(Tce, [ciega, visible], [Decision(ciega)]).Single(g => g.OcultaAlGestorCae);

        r.NoComparables.Should().Be(expuesta ? 1 : 0);
        r.AprobacionesConfirmadas.Should().Be(expuesta ? 0 : 1);
    }

    [Fact]
    public void El_cierre_de_un_sucesor_solo_expone_el_PDF_anterior_del_mismo_Tenant_TEC()
    {
        var anterior = Propuesta() with { PropuestaEnUtc = Ahora.AddMinutes(-3) };
        var copia = Propuesta();
        var ajena = Propuesta();
        ajena = ajena with { Original = ajena.Original with { TenantOrigenId = Guid.NewGuid() } };
        var sucesor = anterior.Original with
        {
            DocumentoOrigenId = Guid.NewGuid(),
            HuellaOriginalSha256 = new string('b', 64)
        };
        var cierre = VeredictoInbound.Validar(sucesor, ViaVeredictoInbound.Manual, Persona, Ahora.AddMinutes(-2));
        typeof(EntidadConTenant).GetProperty(nameof(EntidadConTenant.TenantId))!.SetValue(cierre, Tce);
        cierre.Materializar(Guid.NewGuid(), Ahora);
        anterior = anterior with { CierreReservaEnUtc = cierre.MaterializadoEnUtc };
        var resultado = MedicionSombraInbound.Calcular(Tce, [anterior, copia, ajena],
            [cierre, Decision(copia), Decision(ajena)]).Single();

        resultado.SinVeredictoDefinitivo.Should().Be(1);
        resultado.NoComparablesPorMotivo[MotivoExclusionSombra.ExposicionPrevia].Should().Be(1);
        resultado.AprobacionesConfirmadas.Should().Be(1);
    }

    [Fact]
    public void El_descarte_no_es_un_acierto_ni_permite_reabrir_el_cotejo_ciego()
    {
        var fila = Propuesta() with { PropuestaEnUtc = Ahora.AddMinutes(-10) };
        var descarte = VeredictoInbound.Validar(fila.Original, ViaVeredictoInbound.Manual, Persona, Ahora.AddMinutes(-5));
        typeof(EntidadConTenant).GetProperty(nameof(EntidadConTenant.TenantId))!.SetValue(descarte, Tce);
        descarte.Descartar(Ahora.AddMinutes(-3));
        var copia = Propuesta();
        var resultado = MedicionSombraInbound.Calcular(Tce, [fila, copia], [descarte, Decision(fila), Decision(copia)]).Single();
        resultado.NoComparablesPorMotivo[MotivoExclusionSombra.ExposicionPrevia].Should().Be(2);
        resultado.AprobacionesConfirmadas.Should().Be(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Otra_propuesta_fechada_antes_del_cierre_no_demuestra_que_el_ZIP_la_viera(bool solapada)
    {
        var primera = Propuesta() with { PropuestaEnUtc = Ahora.AddMinutes(-10) };
        var copia = Propuesta();
        var previa = VeredictoInbound.Validar(primera.Original, ViaVeredictoInbound.Manual, Persona, Ahora.AddMinutes(-5));
        typeof(EntidadConTenant).GetProperty(nameof(EntidadConTenant.TenantId))!.SetValue(previa, Tce);
        previa.Materializar(Guid.NewGuid(), Ahora.AddMinutes(-3));
        var pendientes = new List<ObservacionValidacionInbound> { primera, copia };
        if (solapada)
            pendientes.Add(Propuesta() with { PropuestaEnUtc = Ahora.AddMinutes(-6) });
        var r = MedicionSombraInbound.Calcular(Tce, pendientes, [previa, Decision(copia)]).Single();
        r.AprobacionesConfirmadas.Should().Be(1);
        r.NoComparablesPorMotivo[MotivoExclusionSombra.ExposicionPrevia].Should().Be(1);
    }

    [Fact]
    public void La_muestra_no_se_contamina_con_propuestas_de_otros_Tenants()
    {
        var ciega = Propuesta();
        var otroTce = ciega with { OcultaAlGestorCae = false, TenantTceId = Guid.NewGuid() };
        var otroTec = ciega with
        {
            OcultaAlGestorCae = false,
            Original = ciega.Original with { TenantOrigenId = Guid.NewGuid() },
        };
        var r = MedicionSombraInbound.Calcular(Tce, [ciega, otroTce, otroTec], [Decision(ciega)]).Single(g => g.OcultaAlGestorCae);
        r.AprobacionesConfirmadas.Should().Be(1);
    }
}
