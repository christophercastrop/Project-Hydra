using CaeManager.Application.Retencion;
using CaeManager.Domain.Asignaciones;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Retencion;

/// <summary>
/// El criterio de purga de Documentos (decisión del 2026-11-18): plazo efectivo = tipo ?? Tenant propietario, inicio =
/// <see cref="CriterioInicioRetencion.EventoMasTemprano"/> entre el evento del Documento, su sustitución y, si es
/// de un Trabajador cesado, su cese. Se ejecuta aquí sobre LINQ a objetos; la traducción a SQL la prueba la suite de
/// integración en CI.
/// </summary>
public class CriterioPurgaDocumentosTests
{
    private static readonly DateOnly Hoy = new(2031, 6, 10);
    private static readonly Guid Cliente = Guid.NewGuid();

    [Fact]
    public void Un_tipo_sin_plazo_propio_hereda_el_del_Tenant_propietario()
    {
        var tipo = Tipo(null);
        var cumplido = Doc(tipo, new DateOnly(2020, 1, 1), vence: new DateOnly(2026, 6, 10));
        var pendiente = Doc(tipo, new DateOnly(2020, 1, 1), vence: new DateOnly(2026, 6, 11));

        var candidatos = Candidatos([tipo], aniosTenant: 5, cumplido, pendiente);

        candidatos.Should().ContainSingle().Which.Should().Be(new CandidatoPurgaDocumento(cumplido.Id, 5));
    }

    [Fact]
    public void El_plazo_del_tipo_manda_sobre_el_del_Tenant_propietario_en_los_dos_sentidos()
    {
        var corto = Tipo(2);
        var largo = Tipo(5);
        var vence = new DateOnly(2029, 1, 1);
        var delCorto = Doc(corto, new DateOnly(2020, 1, 1), vence);
        var delLargo = Doc(largo, new DateOnly(2020, 1, 1), vence);

        // Tenant propietario con 3 años: el tipo de 2 años purga antes; el de 5 conserva aunque el Tenant purgaría.
        var candidatos = Candidatos([corto, largo], aniosTenant: 3, delCorto, delLargo);

        candidatos.Should().ContainSingle().Which.Should().Be(new CandidatoPurgaDocumento(delCorto.Id, 2));
    }

    [Fact]
    public void Una_version_sustituida_antes_de_su_vencimiento_cuenta_desde_la_sustitucion()
    {
        var tipo = Tipo(null);
        var documento = Doc(tipo, new DateOnly(2025, 1, 1), vence: new DateOnly(2030, 1, 1));
        Sustituir(documento, new DateTime(2026, 3, 1, 9, 0, 0, DateTimeKind.Utc));

        Candidatos([tipo], aniosTenant: 5, documento).Should().ContainSingle(c => c.DocumentoId == documento.Id);
    }

    [Fact]
    public void Una_version_sustituida_despues_de_su_vencimiento_cuenta_desde_el_vencimiento()
    {
        var tipo = Tipo(null);
        var vencidaAntes = Doc(tipo, new DateOnly(2020, 1, 1), vence: new DateOnly(2026, 1, 1));
        Sustituir(vencidaAntes, new DateTime(2027, 1, 1, 9, 0, 0, DateTimeKind.Utc));
        var vencidaDespues = Doc(tipo, new DateOnly(2020, 1, 1), vence: new DateOnly(2027, 1, 1));
        Sustituir(vencidaDespues, new DateTime(2027, 6, 1, 9, 0, 0, DateTimeKind.Utc));

        var candidatos = Candidatos([tipo], aniosTenant: 5, vencidaAntes, vencidaDespues);

        candidatos.Should().ContainSingle().Which.DocumentoId.Should().Be(vencidaAntes.Id);
    }

    /// <summary>
    /// La sustitución cuenta por su día de negocio en Europe/Madrid (<see cref="DiaDeNegocio"/>), como el resto de
    /// fechas del producto: el corte de 5 años es el 2026-06-10, que en Madrid (horario de verano, UTC+2) termina a las
    /// 22:00 UTC. A las 22:00 UTC ya es el 11 en Madrid y se conserva, aunque en UTC todavía sea el 10.
    /// </summary>
    [Fact]
    public void La_sustitucion_cuenta_por_su_dia_de_negocio_en_Madrid_hasta_el_final_del_dia_de_corte()
    {
        var tipo = Tipo(null);
        var ultimoInstante = Doc(tipo, new DateOnly(2025, 1, 1), vence: new DateOnly(2030, 1, 1));
        Sustituir(ultimoInstante, new DateTime(2026, 6, 10, 21, 59, 59, DateTimeKind.Utc));
        var diaSiguienteEnMadrid = Doc(tipo, new DateOnly(2025, 1, 1), vence: new DateOnly(2030, 1, 1));
        Sustituir(diaSiguienteEnMadrid, new DateTime(2026, 6, 10, 22, 0, 0, DateTimeKind.Utc));

        DiaDeNegocio.De(diaSiguienteEnMadrid.SustituidoEnUtc!.Value).Should().Be(new DateOnly(2026, 6, 11));

        var candidatos = Candidatos([tipo], aniosTenant: 5, ultimoInstante, diaSiguienteEnMadrid);

        candidatos.Should().ContainSingle().Which.DocumentoId.Should().Be(ultimoInstante.Id);
    }

    /// <summary>En horario de invierno (UTC+1) el día de corte en Madrid termina a las 23:00 UTC.</summary>
    [Fact]
    public void En_horario_de_invierno_el_dia_de_corte_en_Madrid_termina_a_las_23_UTC()
    {
        var tipo = Tipo(null);
        var hoy = new DateOnly(2031, 1, 10);
        var ultimoInstante = Doc(tipo, new DateOnly(2025, 1, 1), vence: new DateOnly(2030, 1, 1));
        Sustituir(ultimoInstante, new DateTime(2026, 1, 10, 22, 59, 59, DateTimeKind.Utc));
        var diaSiguienteEnMadrid = Doc(tipo, new DateOnly(2025, 1, 1), vence: new DateOnly(2030, 1, 1));
        Sustituir(diaSiguienteEnMadrid, new DateTime(2026, 1, 10, 23, 0, 0, DateTimeKind.Utc));

        CriterioPurgaDocumentos.Candidatos(
                new[] { ultimoInstante, diaSiguienteEnMadrid }.AsQueryable(), new[] { tipo }.AsQueryable(),
                Array.Empty<Trabajador>().AsQueryable(), Array.Empty<Asignacion>().AsQueryable(), VisitasDePrueba.Ninguna, 5, hoy)
            .Should().ContainSingle().Which.DocumentoId.Should().Be(ultimoInstante.Id);
    }

    [Fact]
    public void Sin_vencimiento_cuenta_desde_la_emision()
    {
        var tipo = Tipo(null);
        var cumplido = Doc(tipo, new DateOnly(2026, 6, 10), vence: null);
        var pendiente = Doc(tipo, new DateOnly(2026, 6, 11), vence: null);

        Candidatos([tipo], aniosTenant: 5, cumplido, pendiente)
            .Should().ContainSingle().Which.DocumentoId.Should().Be(cumplido.Id);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(6)]
    public void Un_plazo_fuera_de_rango_no_purga_nada(int aniosTenant)
    {
        // Falla cerrado: un valor que se colara en la base sin pasar por el dominio ni el CHECK no casa con ninguna rama.
        var tipo = Tipo(null);
        var documento = Doc(tipo, new DateOnly(2000, 1, 1), vence: new DateOnly(2001, 1, 1));

        Candidatos([tipo], aniosTenant, documento).Should().BeEmpty();
    }

    /// <summary>
    /// Coherencia con la regla de dominio: para cada plazo de 1 a 5 años y una rejilla de fechas, el criterio en
    /// consulta decide lo mismo que <see cref="CalculadoraRetencionDocumento.PuedePurgarse"/> con
    /// <see cref="CriterioInicioRetencion.EventoMasTemprano"/>, tomando la sustitución como el otro evento. La rejilla
    /// evita el 29 de febrero, donde la consulta conserva un día más (ver el test siguiente).
    /// </summary>
    [Fact]
    public void Coincide_con_la_calculadora_de_dominio_en_toda_la_rejilla()
    {
        var fechas = new[]
        {
            new DateOnly(2025, 6, 9), new DateOnly(2026, 6, 10), new DateOnly(2026, 6, 11), new DateOnly(2027, 6, 10),
            new DateOnly(2028, 6, 11), new DateOnly(2029, 6, 10), new DateOnly(2030, 6, 10), new DateOnly(2030, 6, 11),
        };

        for (var anios = 1; anios <= 5; anios++)
        {
            var tipo = Tipo(anios);
            var documentos = new List<Documento>();
            foreach (var vence in fechas)
                foreach (var sustituido in fechas.Select(f => (DateOnly?)f).Append(null))
                {
                    var documento = Doc(tipo, new DateOnly(2024, 1, 1), vence);
                    if (sustituido is { } s)
                        Sustituir(documento, s.ToDateTime(new TimeOnly(12, 0), DateTimeKind.Utc));
                    documentos.Add(documento);
                }

            var candidatos = Candidatos([tipo], aniosTenant: 5, [.. documentos]).Select(c => c.DocumentoId).ToHashSet();

            foreach (var documento in documentos)
            {
                var esperado = CalculadoraRetencionDocumento.PuedePurgarse(
                    documento.FechaEmision, documento.FechaVencimiento,
                    documento.SustituidoEnUtc is { } s ? DiaDeNegocio.De(s) : null,
                    Hoy, anios, CriterioInicioRetencion.EventoMasTemprano);
                candidatos.Contains(documento.Id).Should().Be(esperado,
                    $"plazo {anios}, vence {documento.FechaVencimiento}, sustituido {documento.SustituidoEnUtc}");
            }
        }
    }

    [Fact]
    public void Con_un_inicio_en_29_de_febrero_la_consulta_conserva_un_dia_mas_que_la_calculadora()
    {
        // 2028-02-29 + 1 año = 2029-02-28 para la calculadora; la consulta corta en 2029-02-28 − 1 año = 2028-02-28 y
        // todavía no lo alcanza. El desvío es de un día y siempre hacia conservar, nunca hacia purgar antes.
        var tipo = Tipo(1);
        var documento = Doc(tipo, new DateOnly(2026, 1, 1), vence: new DateOnly(2028, 2, 29));
        var hoy = new DateOnly(2029, 2, 28);

        CalculadoraRetencionDocumento.PuedePurgarse(
            documento.FechaEmision, documento.FechaVencimiento, null, hoy, 1, CriterioInicioRetencion.EventoMasTemprano)
            .Should().BeTrue();
        CriterioPurgaDocumentos.Candidatos(new[] { documento }.AsQueryable(), new[] { tipo }.AsQueryable(),
                Array.Empty<Trabajador>().AsQueryable(), Array.Empty<Asignacion>().AsQueryable(), VisitasDePrueba.Ninguna, 5, hoy)
            .Should().BeEmpty();
        CriterioPurgaDocumentos.Candidatos(new[] { documento }.AsQueryable(), new[] { tipo }.AsQueryable(),
                Array.Empty<Trabajador>().AsQueryable(), Array.Empty<Asignacion>().AsQueryable(), VisitasDePrueba.Ninguna, 5, hoy.AddDays(1))
            .Should().ContainSingle();
    }

    /// <summary>
    /// El cese del Trabajador es el tercer evento, aunque el Documento siga vigente. Cuenta la fecha más tardía entre su
    /// baja en la Empresa y la de sus Asignaciones. Coincide con la calculadora de dominio en toda la rejilla.
    /// </summary>
    [Fact]
    public void El_cese_del_Trabajador_inicia_el_plazo_como_en_la_calculadora_de_dominio()
    {
        var fechas = new[]
        {
            new DateOnly(2025, 6, 9), new DateOnly(2026, 6, 10), new DateOnly(2026, 6, 11), new DateOnly(2028, 6, 10),
            new DateOnly(2030, 6, 10), new DateOnly(2030, 6, 11), new DateOnly(2032, 1, 1),
        };

        for (var anios = 1; anios <= 5; anios++)
            foreach (var vence in fechas)
                foreach (var cese in fechas)
                {
                    var tipo = Tipo(anios);
                    var deBajaDespues = TrabajadorConBaja(cese);
                    var deBajaAntes = TrabajadorConBaja(cese.AddYears(-1));
                    var documento = DocDe(deBajaDespues, tipo, vence);
                    var esperado = CalculadoraRetencionDocumento.PuedePurgarse(
                        documento.FechaEmision, vence, cese, Hoy, anios, CriterioInicioRetencion.EventoMasTemprano);

                    (CandidatosCon(deBajaDespues, [Baja(deBajaDespues, cese.AddYears(-1))], tipo, documento).Count == 1)
                        .Should().Be(esperado, $"manda la baja en la Empresa: plazo {anios}, vence {vence}, cese {cese}");
                    (CandidatosCon(deBajaAntes, [Baja(deBajaAntes, cese.AddYears(-1)), Baja(deBajaAntes, cese)], tipo,
                            DocDe(deBajaAntes, tipo, vence)).Count == 1)
                        .Should().Be(esperado, $"manda la última Asignación: plazo {anios}, vence {vence}, cese {cese}");
                }
    }

    [Fact]
    public void Sin_cese_el_Documento_vigente_del_Trabajador_se_conserva()
    {
        var tipo = Tipo(1);
        var hace2Anios = Hoy.AddYears(-2);
        var cesado = TrabajadorConBaja(hace2Anios);
        var contratado = TrabajadorConBaja(null);
        var documento = DocDe(cesado, tipo, vence: Hoy.AddYears(1));

        CandidatosCon(cesado, [Baja(cesado, hace2Anios)], tipo, documento).Should().ContainSingle("control: con el cese cumplido se propone");
        CandidatosCon(cesado, [], tipo, documento).Should().ContainSingle("la baja en la Empresa basta sin Asignaciones");
        CandidatosCon(cesado, [Baja(cesado, hace2Anios), new Asignacion(cesado.Id, Guid.NewGuid(), Hoy.AddMonths(-1))], tipo, documento)
            .Should().BeEmpty("una Asignación activa mantiene la relación");
        CandidatosCon(contratado, [Baja(contratado, hace2Anios)], tipo, DocDe(contratado, tipo, Hoy.AddYears(1)))
            .Should().BeEmpty("sigue contratado aunque terminaran todas sus Asignaciones");
        CandidatosCon(TrabajadorConBaja(hace2Anios), [], tipo, documento).Should().BeEmpty("la baja es de otro Trabajador");
        CandidatosCon(cesado, [Baja(cesado, hace2Anios)], tipo, Doc(tipo, new DateOnly(2024, 1, 1), Hoy.AddYears(1)))
            .Should().BeEmpty("un Documento que no es de Trabajador no mira el cese");
    }

    /// <summary>Un Documento emitido después del cese no hereda un plazo ya cumplido: cuenta desde su emisión.</summary>
    [Fact]
    public void Un_Documento_emitido_despues_del_cese_cuenta_desde_su_emision()
    {
        // El dominio no admite una emisión futura: el día de la purga es aquí uno ya pasado, y no Hoy (2031).
        var hoy = new DateOnly(2026, 6, 10);
        var tipo = Tipo(1);
        var cesado = TrabajadorConBaja(hoy.AddYears(-6));
        Documento Emitido(DateOnly emision) => Documento.DeTrabajador(
            cesado.Id, tipo.Id, emision, VigenciaDocumento.VenceEl(hoy.AddYears(1)));

        CandidatosCon(cesado, [], tipo, Emitido(hoy.AddMonths(-2)), hoy).Should().BeEmpty();
        CandidatosCon(cesado, [], tipo, Emitido(hoy.AddYears(-1).AddDays(1)), hoy).Should().BeEmpty();
        CandidatosCon(cesado, [], tipo, Emitido(hoy.AddYears(-1)), hoy).Should().ContainSingle();
    }

    [Fact]
    public void La_anonimizacion_al_inicio_del_dia_siguiente_al_corte_aun_no_permite_purgar()
    {
        var tipo = Tipo(5);
        var limite = DiaDeNegocio.InicioEnUtc(Hoy.AddYears(-5).AddDays(1));
        var anterior = TrabajadorConBaja(Hoy.AddYears(-6));
        var enLimite = TrabajadorConBaja(Hoy.AddYears(-6));
        anterior.Anonimizar(limite.AddTicks(-1));
        enLimite.Anonimizar(limite);

        CandidatosCon(anterior, [], tipo, DocDe(anterior, tipo, Hoy.AddYears(1))).Should().ContainSingle();
        CandidatosCon(enLimite, [], tipo, DocDe(enLimite, tipo, Hoy.AddYears(1))).Should().BeEmpty();
    }

    [Fact]
    public void La_anonimizacion_no_adelanta_la_purga_al_borrar_una_baja_posterior_al_corte()
    {
        var tipo = Tipo(5);
        var trabajador = TrabajadorConBaja(Hoy.AddYears(-2));
        var vigente = DocDe(trabajador, tipo, Hoy.AddYears(1));
        var vencido = DocDe(trabajador, tipo, Hoy.AddYears(-6));
        CandidatosCon(trabajador, [], tipo, vigente).Should().BeEmpty();

        trabajador.Anonimizar(DiaDeNegocio.InicioEnUtc(Hoy.AddYears(-1)));

        CandidatosCon(trabajador, [], tipo, vigente).Should().BeEmpty();
        CandidatosCon(trabajador, [], tipo, vencido).Should().ContainSingle("el vencimiento es independiente del cese");
    }

    /// <summary>La papelera y la anonimización acreditan el cese. Una Asignación posterior puede retrasarlo.</summary>
    [Fact]
    public void Un_Trabajador_en_la_papelera_o_anonimizado_consta_como_cesado()
    {
        var tipo = Tipo(1);
        var enPapelera = TrabajadorConBaja(null);
        enPapelera.MarcarComoEliminado(Guid.NewGuid());
        var hoyReal = DiaDeNegocio.Hoy();
        var documento = DocDe(enPapelera, tipo, hoyReal.AddYears(5));

        CandidatosCon(enPapelera, [], tipo, documento, hoyReal.AddYears(1).AddDays(-1)).Should().BeEmpty("aún no se cumple el año");
        CandidatosCon(enPapelera, [], tipo, documento, hoyReal.AddYears(1).AddDays(1)).Should().ContainSingle();

        var anonimizado = TrabajadorConBaja(Hoy.AddYears(-3));
        anonimizado.Anonimizar(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var delAnonimizado = DocDe(anonimizado, tipo, Hoy.AddYears(1));
        CandidatosCon(anonimizado, [Baja(anonimizado, Hoy.AddYears(-2))], tipo, delAnonimizado).Should().ContainSingle();
        CandidatosCon(anonimizado, [Baja(anonimizado, Hoy.AddMonths(-6))], tipo, delAnonimizado).Should().BeEmpty();
    }

    /// <summary>La última Visita retrasa el cese con el corte de cada Documento: el del plazo de su tipo.</summary>
    [Fact]
    public void La_ultima_Visita_del_Trabajador_retrasa_el_inicio_por_el_cese()
    {
        var tipo = Tipo(1);
        var corte = Hoy.AddYears(-1);
        var cesado = TrabajadorConBaja(Hoy.AddYears(-6));
        var documento = DocDe(cesado, tipo, vence: Hoy.AddYears(1));
        List<CandidatoPurgaDocumento> Con(IQueryable<FinDeVisitaDeTrabajador> visitas, TipoDocumento? otroTipo = null) =>
            CandidatosCon(cesado, [], otroTipo ?? tipo, otroTipo is null ? documento : DocDe(cesado, otroTipo, Hoy.AddYears(1)), visitas: visitas);

        Con(VisitasDePrueba.Hasta(corte).Con(cesado)).Should().ContainSingle("termina el mismo día de corte");
        Con(VisitasDePrueba.Hasta(corte.AddDays(1)).Con(cesado)).Should().BeEmpty();
        Con(VisitasDePrueba.Hasta(Hoy.AddMonths(1)).Con(cesado)).Should().BeEmpty("una Visita futura también cuenta");
        Con(VisitasDePrueba.Cancelada(corte.AddDays(1)).Con(cesado)).Should().ContainSingle("cancelada no cuenta");
        Con(VisitasDePrueba.EnPapelera(corte.AddDays(1)).Con(cesado)).Should().ContainSingle("en la papelera no cuenta");
        Con(VisitasDePrueba.Hasta(corte.AddDays(1)).Con()).Should().ContainSingle("se le quitó de la Visita");
        Con(VisitasDePrueba.Hasta(corte.AddDays(1)).Con(TrabajadorConBaja(null))).Should().ContainSingle("es de otro Trabajador");

        var tipoDe5 = Tipo(5);
        Con(VisitasDePrueba.Hasta(Hoy.AddYears(-5)).Con(cesado), tipoDe5).Should().ContainSingle();
        Con(VisitasDePrueba.Hasta(corte).Con(cesado), tipoDe5).Should().BeEmpty("con 5 años el corte de este Documento es anterior");
    }

    [Fact]
    public void La_Visita_no_es_un_cese_ni_cambia_los_otros_eventos_del_Documento()
    {
        var tipo = Tipo(1);
        var contratado = TrabajadorConBaja(null);
        var futura = VisitasDePrueba.Hasta(Hoy.AddMonths(1)).Con(contratado);

        CandidatosCon(contratado, [], tipo, DocDe(contratado, tipo, Hoy.AddYears(1)),
                visitas: VisitasDePrueba.Hasta(Hoy.AddYears(-4)).Con(contratado))
            .Should().BeEmpty("sin baja ni papelera no hay cese");
        CandidatosCon(contratado, [], tipo, DocDe(contratado, tipo, Hoy.AddYears(-2)), visitas: futura)
            .Should().ContainSingle("cuenta su propio vencimiento");
        CandidatosCon(contratado, [], tipo, Doc(tipo, new DateOnly(2024, 1, 1), Hoy.AddYears(-2)), visitas: futura)
            .Should().ContainSingle("un Documento que no es de Trabajador no mira las Visitas");
    }

    private static List<CandidatoPurgaDocumento> CandidatosCon(
        Trabajador trabajador, Asignacion[] asignaciones, TipoDocumento tipo, Documento documento, DateOnly? hoy = null,
        IQueryable<FinDeVisitaDeTrabajador>? visitas = null) =>
        [.. CriterioPurgaDocumentos.Candidatos(
            new[] { documento }.AsQueryable(), new[] { tipo }.AsQueryable(), new[] { trabajador }.AsQueryable(),
            asignaciones.AsQueryable(), visitas ?? VisitasDePrueba.Ninguna, 5, hoy ?? Hoy)];

    private static Trabajador TrabajadorConBaja(DateOnly? baja)
    {
        var trabajador = Trabajador.DeEmpresa(
            Guid.NewGuid(), "Manuel", "Moreno", "AB1234567", new DateOnly(1985, 1, 1), null, null, null);
        trabajador.ActualizarFicha(null, null, new DateOnly(1985, 1, 1), null, null, null, baja, null, null, null, null);
        return trabajador;
    }

    private static Documento DocDe(Trabajador trabajador, TipoDocumento tipo, DateOnly vence) =>
        Documento.DeTrabajador(trabajador.Id, tipo.Id, new DateOnly(2024, 1, 1), VigenciaDocumento.VenceEl(vence));

    private static Asignacion Baja(Trabajador trabajador, DateOnly fecha)
    {
        var asignacion = new Asignacion(trabajador.Id, Guid.NewGuid(), fecha.AddYears(-1));
        asignacion.DarDeBaja(fecha);
        return asignacion;
    }

    private static List<CandidatoPurgaDocumento> Candidatos(TipoDocumento[] tipos, int aniosTenant, params Documento[] documentos) =>
        [.. CriterioPurgaDocumentos.Candidatos(
            documentos.AsQueryable(), tipos.AsQueryable(), Array.Empty<Trabajador>().AsQueryable(),
            Array.Empty<Asignacion>().AsQueryable(), VisitasDePrueba.Ninguna, aniosTenant, Hoy)];

    private static TipoDocumento Tipo(int? anios)
    {
        var tipo = new TipoDocumento("Tipo", vigenciaMeses: 12, aplicaVencimientoAutomatico: false, orden: 1, AmbitoAplicacion.Cliente);
        tipo.FijarPlazoRetencionDocumentos(anios);
        return tipo;
    }

    private static Documento Doc(TipoDocumento tipo, DateOnly emision, DateOnly? vence) =>
        Documento.DeCliente(Cliente, tipo.Id, emision, vence is { } v ? VigenciaDocumento.VenceEl(v) : VigenciaDocumento.NoCaduca);

    private static void Sustituir(Documento documento, DateTime enUtc) =>
        documento.SustituirPor(
            Documento.DeCliente(Cliente, documento.TipoDocumentoId, new DateOnly(2026, 1, 1), VigenciaDocumento.NoCaduca),
            MotivoSustitucionDocumento.Renovacion, enUtc);
}
