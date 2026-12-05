using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Inbound.Requisitos;

/// <summary>
/// Retirar con fecha, sin borrado (B15b-5, decisión del 2026-12-05): lo ya vivido de un ajuste del contrato es inmutable (D-1 a)
/// y una Actividad se quita con fecha de hoy o futura (D-2). Los tipos de documento y las Actividades son inventados.
/// </summary>
public class RetirarConFechaTests
{
    private static readonly DateOnly Hoy = new(2026, 12, 5);
    private static readonly DateOnly Manana = Hoy.AddDays(1);
    private static readonly DateTime AhoraUtc = new(2026, 12, 5, 9, 30, 0, DateTimeKind.Utc);
    private static readonly Guid Contrato = Guid.NewGuid();
    private static readonly Guid Autor = Guid.NewGuid();
    private static readonly Guid GestorCae = Guid.NewGuid();

    private static readonly AtributosRequisito Basicos = new(
        OrigenRequisito.PropioTenant, ModoVigenciaRequisito.LaPoneElDocumento, VigenciaMeses: null, ToleranciaDias: null,
        BloqueaAcceso: true, Criterio: null, DestinatarioRequisito.Todos, TiposContratacion.Todos, [],
        AmbitoDocumentoRequisito.GeneralTec);

    private static readonly AtributosInclusionRequisito Inclusion = new(
        ModoVigenciaRequisito.Fija, VigenciaMeses: 12, ToleranciaDias: null, BloqueaAcceso: true, TiposContratacion.Todos,
        BloqueaPago: true, Criterio: null, AmbitoDocumentoRequisito.EspecificoTce);

    private static readonly ValoresModificadosRequisito SinBloqueo = new(null, null, null, BloqueaAcceso: false);

    private static TipoDocumento Tipo()
    {
        var tipo = new TipoDocumento("Tipo de prueba", null, false, 0, AmbitoAplicacion.Trabajador,
            sensibilidad: SensibilidadDocumental.DatosPersonales);
        tipo.EstablecerGrupo(GrupoTipoDocumento.RelacionLaboral);
        return tipo;
    }

    private static (RequisitoPlantilla Requisito, TipoDocumento Tipo) Requisito()
    {
        var tipo = Tipo();
        return (PlantillaRequisitos.ParaCentro(Guid.NewGuid()).AnadirRequisito(tipo, null, Basicos), tipo);
    }

    private static AjusteRequisitoContrato Modificacion((RequisitoPlantilla Requisito, TipoDocumento Tipo) requisito, DateOnly desde) =>
        AjusteRequisitoContrato.Modificar(Contrato, requisito.Requisito, requisito.Tipo, SinBloqueo, "Trabajos en altura", Autor, desde, null, Hoy);

    // ---- Ajustes: anular ----

    [Fact]
    public void Un_ajuste_que_empieza_despues_de_hoy_se_anula_con_motivo_quien_y_cuando_y_no_vale_ningun_dia()
    {
        var ajuste = Modificacion(Requisito(), Manana);

        ajuste.Anular("  Ya no hace falta  ", GestorCae, AhoraUtc);

        ajuste.AnuladoEnUtc.Should().Be(AhoraUtc);
        ajuste.AnuladoPorUsuarioId.Should().Be(GestorCae);
        ajuste.MotivoAnulacion.Should().Be("Ya no hace falta");
        ajuste.EstaVigente(Manana).Should().BeFalse("lo anulado no cuenta ningún día");
        ajuste.EstaVigente(Hoy.AddYears(1)).Should().BeFalse();
        ajuste.VigenteDesde.Should().Be(Manana, "anular no cambia nada más");
        ajuste.VigenteHasta.Should().BeNull();
        ajuste.BloqueaAcceso.Should().BeFalse();
    }

    [Fact]
    public void Un_ajuste_ya_empezado_no_se_anula_se_acaba()
    {
        var hoy = Modificacion(Requisito(), Hoy);
        var manana = Modificacion(Requisito(), Manana);

        FluentActions.Invoking(() => hoy.Anular("Motivo", GestorCae, AhoraUtc))
            .Should().Throw<InvalidOperationException>("el que empieza hoy ya ha empezado");
        FluentActions.Invoking(() => manana.Anular("Motivo", GestorCae, AhoraUtc.AddDays(3)))
            .Should().Throw<InvalidOperationException>("tres días después, el que empezaba mañana ya ha empezado");
        hoy.AnuladoEnUtc.Should().BeNull();
        manana.AnuladoEnUtc.Should().BeNull();
        hoy.EstaVigente(Hoy).Should().BeTrue();
    }

    [Fact]
    public void Hoy_al_anular_un_ajuste_es_el_dia_de_Madrid_de_la_hora_de_anular_no_su_dia_UTC()
    {
        // El 05/12/2026 a las 23:30 UTC ya es el 06/12 a las 00:30 en Madrid (CET, UTC+1): el ajuste que empieza el 06/12 ya
        // ha empezado, aunque el día UTC de esa hora todavía sea el 05/12.
        var pasadaLaMedianocheDeMadrid = new DateTime(2026, 12, 5, 23, 30, 0, DateTimeKind.Utc);
        var antesDeLaMedianocheDeMadrid = new DateTime(2026, 12, 5, 22, 59, 0, DateTimeKind.Utc);
        var empiezaManana = Modificacion(Requisito(), Manana);

        FluentActions.Invoking(() => empiezaManana.Anular("Motivo", GestorCae, pasadaLaMedianocheDeMadrid))
            .Should().Throw<InvalidOperationException>("en Madrid ya es su primer día");
        empiezaManana.AnuladoEnUtc.Should().BeNull();

        empiezaManana.Anular("Motivo", GestorCae, antesDeLaMedianocheDeMadrid);
        empiezaManana.AnuladoEnUtc.Should().Be(antesDeLaMedianocheDeMadrid, "a las 23:59 de Madrid aún no ha empezado");
    }

    [Fact]
    public void Se_anula_una_sola_vez_y_lo_anulado_ya_no_cambia()
    {
        var requisito = Requisito();
        var ajuste = Modificacion(requisito, Manana);
        ajuste.Anular("Ya no hace falta", GestorCae, AhoraUtc);

        FluentActions.Invoking(() => ajuste.Anular("Otra vez", GestorCae, AhoraUtc)).Should().Throw<InvalidOperationException>();
        FluentActions.Invoking(() => ajuste.EditarModificacion(requisito.Requisito, requisito.Tipo, SinBloqueo, "Otro", Manana, null, Hoy))
            .Should().Throw<InvalidOperationException>();
        FluentActions.Invoking(() => ajuste.Acabar(Hoy.AddDays(10), Hoy)).Should().Throw<InvalidOperationException>();
        ajuste.MotivoAnulacion.Should().Be("Ya no hace falta");
        ajuste.VigenteHasta.Should().BeNull();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Anular_exige_motivo_de_como_mucho_500_caracteres_y_quien_anula(string motivo)
    {
        var ajuste = Modificacion(Requisito(), Manana);

        FluentActions.Invoking(() => ajuste.Anular(motivo, GestorCae, AhoraUtc)).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => ajuste.Anular(new string('x', AjusteRequisitoContrato.LongitudMaximaMotivoAnulacion + 1), GestorCae, AhoraUtc))
            .Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => ajuste.Anular("Motivo", Guid.Empty, AhoraUtc)).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => ajuste.Anular("Motivo", GestorCae, DateTime.SpecifyKind(AhoraUtc, DateTimeKind.Unspecified)))
            .Should().Throw<ArgumentException>();
        ajuste.AnuladoEnUtc.Should().BeNull();

        ajuste.Anular(new string('x', AjusteRequisitoContrato.LongitudMaximaMotivoAnulacion), GestorCae, AhoraUtc);
        ajuste.AnuladoEnUtc.Should().NotBeNull("500 caracteres caben");
    }

    // ---- Ajustes: lo ya vivido no cambia (D-1 a) ----

    [Fact]
    public void Un_ajuste_ya_empezado_no_cambia_ni_sus_valores_ni_su_inicio()
    {
        var requisito = Requisito();
        var modificacion = Modificacion(requisito, Hoy);
        var tipo = Tipo();
        var inclusion = AjusteRequisitoContrato.Incluir(Contrato, tipo, Inclusion, "Exigencia del contrato", Autor, Hoy, null, Hoy);

        FluentActions.Invoking(() => modificacion.EditarModificacion(requisito.Requisito, requisito.Tipo,
                new ValoresModificadosRequisito(null, null, 3, null), "Motivo", Manana, null, Hoy))
            .Should().Throw<InvalidOperationException>();
        FluentActions.Invoking(() => inclusion.EditarInclusion(tipo, Inclusion with { BloqueaAcceso = false }, "Motivo", Manana, null, Hoy))
            .Should().Throw<InvalidOperationException>();
        modificacion.BloqueaAcceso.Should().BeFalse();
        modificacion.ToleranciaDias.Should().BeNull();
        inclusion.BloqueaAcceso.Should().Be(true);
    }

    [Fact]
    public void Un_ajuste_futuro_se_edita_pero_su_inicio_sigue_despues_de_hoy()
    {
        var requisito = Requisito();
        var ajuste = Modificacion(requisito, Hoy.AddDays(10));

        FluentActions.Invoking(() => ajuste.EditarModificacion(requisito.Requisito, requisito.Tipo, SinBloqueo, "Motivo", Hoy, null, Hoy))
            .Should().Throw<ArgumentException>("llevar el inicio a hoy reescribiría un día que ya se está viviendo");
        FluentActions.Invoking(() => ajuste.EditarModificacion(requisito.Requisito, requisito.Tipo, SinBloqueo, "Motivo", Hoy.AddDays(-1), null, Hoy))
            .Should().Throw<ArgumentException>();
        ajuste.VigenteDesde.Should().Be(Hoy.AddDays(10));

        ajuste.EditarModificacion(requisito.Requisito, requisito.Tipo, SinBloqueo, "Motivo", Manana, null, Hoy);
        ajuste.VigenteDesde.Should().Be(Manana);
    }

    [Fact]
    public void En_un_ajuste_ya_empezado_solo_se_mueve_el_fin_y_nunca_a_antes_de_hoy()
    {
        var ajuste = Modificacion(Requisito(), Hoy.AddDays(-10));

        ajuste.Acabar(Hoy.AddDays(20), Hoy);
        ajuste.VigenteHasta.Should().Be(Hoy.AddDays(20));
        ajuste.Acabar(null, Hoy);
        ajuste.VigenteHasta.Should().BeNull("alargarlo sin fin no reescribe ningún día vivido");
        ajuste.Acabar(Hoy, Hoy);
        ajuste.VigenteHasta.Should().Be(Hoy);
        ajuste.EstaVigente(Hoy).Should().BeTrue("el fin es inclusivo");

        FluentActions.Invoking(() => Modificacion(Requisito(), Hoy.AddDays(-10)).Acabar(Hoy.AddDays(-1), Hoy))
            .Should().Throw<ArgumentException>();
        ajuste.VigenteDesde.Should().Be(Hoy.AddDays(-10));
    }

    [Fact]
    public void El_fin_de_un_ajuste_ya_acabado_no_se_mueve()
    {
        var ajuste = Modificacion(Requisito(), Hoy.AddDays(-10));
        ajuste.Retirar(Hoy.AddDays(-3));

        FluentActions.Invoking(() => ajuste.Acabar(null, Hoy)).Should().Throw<InvalidOperationException>();
        FluentActions.Invoking(() => ajuste.Acabar(Hoy.AddDays(5), Hoy)).Should().Throw<InvalidOperationException>();
        ajuste.VigenteHasta.Should().Be(Hoy.AddDays(-3));
    }

    [Fact]
    public void Un_ajuste_futuro_no_se_retira_se_anula_y_su_fin_no_va_antes_de_su_inicio()
    {
        var ajuste = Modificacion(Requisito(), Hoy.AddDays(10));

        FluentActions.Invoking(() => ajuste.Retirar(Hoy)).Should().Throw<InvalidOperationException>();
        FluentActions.Invoking(() => ajuste.Acabar(Hoy.AddDays(5), Hoy)).Should().Throw<ArgumentException>();
        ajuste.Acabar(Hoy.AddDays(15), Hoy);
        ajuste.VigenteHasta.Should().Be(Hoy.AddDays(15));
    }

    // ---- Resolución por capas: lo anulado no cuenta ----

    [Fact]
    public void La_resolucion_no_aplica_un_Modificar_anulado()
    {
        var plantilla = PlantillaRequisitos.ParaCentro(Guid.NewGuid());
        var tipo = Tipo();
        var requisito = plantilla.AnadirRequisito(tipo, null, Basicos);
        var capas = new[] { new RequisitoEnCapa(requisito, TipoPlantillaRequisitos.DeCentro) };
        // Se anuló ayer, cuando aún no había empezado: hoy habría quitado el bloqueo.
        var anulado = AjusteRequisitoContrato.Modificar(Contrato, requisito, tipo, SinBloqueo, "Trabajos en altura", Autor, Hoy, null, Hoy.AddDays(-1));
        anulado.Anular("Ya no hace falta", GestorCae, AhoraUtc.AddDays(-1));

        var resueltos = ResolucionRequisitosPorCapas.Resolver(
            capas, Contrato, "ES", [], [], [anulado], EntidadRequisito.Trabajador, null, null, Hoy);

        resueltos.Should().ContainSingle().Which.Niveles.Should().ContainSingle().Which.BloqueaAcceso
            .Should().BeTrue("un «Modificar» anulado no sustituye nada: manda el requisito");
    }

    [Fact]
    public void La_resolucion_no_anade_un_Incluir_anulado()
    {
        var tipo = Tipo();
        var anulado = AjusteRequisitoContrato.Incluir(Contrato, tipo, Inclusion, "Exigencia del contrato", Autor, Hoy, null, Hoy.AddDays(-1));
        anulado.Anular("Ya no hace falta", GestorCae, AhoraUtc.AddDays(-1));

        ResolucionRequisitosPorCapas.Resolver([], Contrato, "ES", [], [], [anulado], EntidadRequisito.Trabajador, null, null, Hoy)
            .Should().BeEmpty("un «Incluir» anulado no añade ningún nivel");
    }

    // ---- Actividades del contrato (D-2) ----

    private static ActividadCatalogo Soldadura() => new("soldadura", "Soldadura");

    private static ContratoAcceso ContratoQueEmpieza(DateOnly inicio) =>
        ContratoAcceso.Crear(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), inicio, null, null);

    private static ContratoAcceso ContratoYaEmpezado() => ContratoQueEmpieza(Hoy.AddDays(-30));

    /// <summary>Un contrato que empieza el 04/01/2027, después de <see cref="Hoy"/>.</summary>
    private static readonly DateOnly InicioEnEnero = new(2027, 1, 4);

    private static ActividadContrato ActividadDe(ContratoAcceso contrato) =>
        ActividadContrato.Anadir(contrato.Id, Soldadura(), Autor);

    private static ActividadContrato ActividadDe(ContratoAcceso contrato, DateOnly desde) =>
        ActividadContrato.Anadir(contrato, Soldadura(), Autor, desde, Hoy);

    [Fact]
    public void Una_Actividad_se_cierra_con_ultimo_dia_de_hoy_o_futuro_y_vale_hasta_ese_dia()
    {
        var contrato = ContratoYaEmpezado();
        var actividad = ActividadDe(contrato);

        actividad.Cerrar(contrato, Hoy.AddDays(7), "  Acaba la soldadura  ", GestorCae, AhoraUtc);

        actividad.VigenteHasta.Should().Be(Hoy.AddDays(7));
        actividad.CerradaEnUtc.Should().Be(AhoraUtc);
        actividad.CerradaPorUsuarioId.Should().Be(GestorCae);
        actividad.MotivoCierre.Should().Be("Acaba la soldadura");
        actividad.EstaAnulada.Should().BeFalse();
        actividad.EstaVigenteEn(Hoy).Should().BeTrue();
        actividad.EstaVigenteEn(Hoy.AddDays(7)).Should().BeTrue("el último día es inclusivo");
        actividad.EstaVigenteEn(Hoy.AddDays(8)).Should().BeFalse();

        var hoy = ActividadDe(contrato);
        hoy.Cerrar(contrato, Hoy, "Acaba hoy", GestorCae, AhoraUtc);
        hoy.EstaVigenteEn(Hoy).Should().BeTrue();
        hoy.EstaVigenteEn(Manana).Should().BeFalse();
    }

    [Fact]
    public void Una_Actividad_no_se_cierra_con_fecha_pasada_ni_antes_de_su_primer_dia()
    {
        var contrato = ContratoYaEmpezado();
        var actividad = ActividadDe(contrato);
        FluentActions.Invoking(() => actividad.Cerrar(contrato, Hoy.AddDays(-1), "Motivo", GestorCae, AhoraUtc))
            .Should().Throw<ArgumentException>("D-2: nunca con fecha pasada");
        actividad.CerradaEnUtc.Should().BeNull();

        var futura = ActividadDe(contrato, Hoy.AddDays(10));
        FluentActions.Invoking(() => futura.Cerrar(contrato, Hoy.AddDays(9), "Motivo", GestorCae, AhoraUtc))
            .Should().Throw<ArgumentException>();
        futura.Cerrar(contrato, Hoy.AddDays(10), "Un solo día", GestorCae, AhoraUtc);
        futura.EstaVigenteEn(Hoy.AddDays(10)).Should().BeTrue();
        futura.EstaVigenteEn(Hoy.AddDays(9)).Should().BeFalse();
    }

    [Fact]
    public void Sin_primer_dia_propio_en_un_contrato_que_aun_no_empieza_no_se_cierra_antes_de_su_inicio_se_anula()
    {
        var contrato = ContratoQueEmpieza(InicioEnEnero);
        var actividad = ActividadDe(contrato);

        actividad.PrimerDiaEfectivo(contrato).Should().Be(InicioEnEnero, "sin primer día propio empieza con el contrato");
        FluentActions.Invoking(() => actividad.Cerrar(contrato, Hoy, "Motivo", GestorCae, AhoraUtc))
            .Should().Throw<ArgumentException>("acabaría antes de que empiece el contrato: lo que aún no ha empezado se anula");
        FluentActions.Invoking(() => actividad.Cerrar(contrato, InicioEnEnero.AddDays(-1), "Motivo", GestorCae, AhoraUtc))
            .Should().Throw<ArgumentException>();
        actividad.CerradaEnUtc.Should().BeNull();
        actividad.VigenteHasta.Should().BeNull();

        actividad.Anular(contrato, "El contrato cambia de alcance", GestorCae, AhoraUtc);
        actividad.EstaAnulada.Should().BeTrue();
        actividad.EstaVigenteEn(InicioEnEnero).Should().BeFalse();

        var unSoloDia = ActividadDe(contrato);
        unSoloDia.Cerrar(contrato, InicioEnEnero, "Solo el primer día del contrato", GestorCae, AhoraUtc);
        unSoloDia.VigenteHasta.Should().Be(InicioEnEnero, "acabar el día en que empieza el contrato sí es acabar después de empezar");
    }

    [Fact]
    public void El_primer_dia_efectivo_es_el_mas_tardio_entre_el_propio_y_el_inicio_del_contrato()
    {
        var enEnero = ContratoQueEmpieza(InicioEnEnero);
        var empezado = ContratoYaEmpezado();

        ActividadDe(enEnero).PrimerDiaEfectivo(enEnero).Should().Be(InicioEnEnero);
        ActividadDe(enEnero, InicioEnEnero.AddDays(10)).PrimerDiaEfectivo(enEnero).Should().Be(InicioEnEnero.AddDays(10));
        ActividadDe(empezado).PrimerDiaEfectivo(empezado).Should().Be(Hoy.AddDays(-30));
        ActividadDe(empezado, Manana).PrimerDiaEfectivo(empezado).Should().Be(Manana);
        FluentActions.Invoking(() => ActividadDe(enEnero).PrimerDiaEfectivo(empezado))
            .Should().Throw<ArgumentException>("el contrato no es el de la Actividad");
    }

    [Fact]
    public void Una_fila_con_primer_dia_anterior_al_inicio_del_contrato_se_anula_mientras_el_contrato_no_empiece()
    {
        // El dominio ya no crea una Actividad que empiece antes que su contrato, pero la base lo admite: una fila así, con
        // primer día de hoy en un contrato que empieza en enero, aún no ha empezado y se anula; cerrarla hoy dejaría un
        // último día anterior al inicio del contrato.
        var contrato = ContratoQueEmpieza(InicioEnEnero);
        var actividad = ActividadDe(contrato);
        typeof(ActividadContrato).GetProperty(nameof(ActividadContrato.VigenteDesde))!.SetValue(actividad, (DateOnly?)Hoy);

        actividad.PrimerDiaEfectivo(contrato).Should().Be(InicioEnEnero);
        FluentActions.Invoking(() => actividad.Cerrar(contrato, Hoy, "Motivo", GestorCae, AhoraUtc))
            .Should().Throw<ArgumentException>();
        actividad.Anular(contrato, "No se llega a empezar", GestorCae, AhoraUtc);
        actividad.EstaAnulada.Should().BeTrue();
    }

    [Fact]
    public void Una_Actividad_se_cierra_una_sola_vez()
    {
        var contrato = ContratoQueEmpieza(Hoy.AddDays(30));
        var actividad = ActividadDe(contrato);
        actividad.Cerrar(contrato, Hoy.AddDays(40), "Acaba la soldadura", GestorCae, AhoraUtc);

        FluentActions.Invoking(() => actividad.Cerrar(contrato, Hoy.AddDays(50), "Otra vez", GestorCae, AhoraUtc))
            .Should().Throw<InvalidOperationException>();
        FluentActions.Invoking(() => actividad.Anular(contrato, "Otra vez", GestorCae, AhoraUtc))
            .Should().Throw<InvalidOperationException>("anular también es cerrar, y el cierre se escribe una vez");
        FluentActions.Invoking(() => ActividadDe(contrato).Anular(ContratoQueEmpieza(Hoy.AddDays(30)), "Motivo", GestorCae, AhoraUtc))
            .Should().Throw<ArgumentException>("el contrato no es el de la Actividad");
        FluentActions.Invoking(() => ActividadDe(contrato).Cerrar(ContratoQueEmpieza(Hoy.AddDays(30)), Hoy.AddDays(40), "Motivo", GestorCae, AhoraUtc))
            .Should().Throw<ArgumentException>("el contrato no es el de la Actividad");
        actividad.VigenteHasta.Should().Be(Hoy.AddDays(40));
        actividad.MotivoCierre.Should().Be("Acaba la soldadura");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Cerrar_exige_motivo_de_como_mucho_500_caracteres_y_quien_cierra(string motivo)
    {
        var contrato = ContratoYaEmpezado();
        var actividad = ActividadDe(contrato);

        FluentActions.Invoking(() => actividad.Cerrar(contrato, Hoy, motivo, GestorCae, AhoraUtc)).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => actividad.Cerrar(contrato, Hoy, new string('x', ActividadContrato.LongitudMaximaMotivoCierre + 1), GestorCae, AhoraUtc))
            .Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => actividad.Cerrar(contrato, Hoy, "Motivo", Guid.Empty, AhoraUtc)).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => actividad.Cerrar(contrato, Hoy, "Motivo", GestorCae, DateTime.SpecifyKind(AhoraUtc, DateTimeKind.Local)))
            .Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => actividad.Cerrar(contrato, Hoy, "Motivo", GestorCae, DateTime.SpecifyKind(AhoraUtc, DateTimeKind.Unspecified)))
            .Should().Throw<ArgumentException>();
        actividad.CerradaEnUtc.Should().BeNull();
        actividad.VigenteHasta.Should().BeNull();
    }

    [Fact]
    public void Hoy_al_cerrar_una_Actividad_es_el_dia_de_Madrid_de_la_hora_de_cerrar_no_su_dia_UTC()
    {
        // El 05/12/2026 a las 23:30 UTC ya es el 06/12 en Madrid: un último día del 05/12 ya es pasado, aunque el día UTC de
        // esa hora todavía sea el 05/12. A las 22:59 UTC (23:59 en Madrid) aún es hoy.
        var contrato = ContratoYaEmpezado();
        var pasadaLaMedianocheDeMadrid = new DateTime(2026, 12, 5, 23, 30, 0, DateTimeKind.Utc);
        var antesDeLaMedianocheDeMadrid = new DateTime(2026, 12, 5, 22, 59, 0, DateTimeKind.Utc);
        var actividad = ActividadDe(contrato);

        FluentActions.Invoking(() => actividad.Cerrar(contrato, Hoy, "Motivo", GestorCae, pasadaLaMedianocheDeMadrid))
            .Should().Throw<ArgumentException>("en Madrid el 05/12 ya es ayer (D-2)");
        actividad.CerradaEnUtc.Should().BeNull();

        actividad.Cerrar(contrato, Hoy, "Motivo", GestorCae, antesDeLaMedianocheDeMadrid);
        actividad.VigenteHasta.Should().Be(Hoy);

        // Y al anular: la que empieza el 06/12 ya ha empezado a las 23:30 UTC del 05/12.
        var empiezaManana = ActividadDe(contrato, Manana);
        FluentActions.Invoking(() => empiezaManana.Anular(contrato, "Motivo", GestorCae, pasadaLaMedianocheDeMadrid))
            .Should().Throw<InvalidOperationException>("en Madrid ya es su primer día");
        empiezaManana.Anular(contrato, "Motivo", GestorCae, antesDeLaMedianocheDeMadrid);
        empiezaManana.EstaAnulada.Should().BeTrue();
    }

    [Fact]
    public void Solo_se_anula_una_Actividad_que_aun_no_ha_empezado_y_anulada_no_vale_ningun_dia()
    {
        var contrato = ContratoYaEmpezado();
        var futura = ActividadDe(contrato, Hoy.AddDays(10));

        futura.Anular(contrato, "No se llega a soldar", GestorCae, AhoraUtc);

        futura.EstaAnulada.Should().BeTrue();
        futura.VigenteHasta.Should().BeNull("anular es cerrar sin último día");
        futura.CerradaEnUtc.Should().Be(AhoraUtc);
        futura.MotivoCierre.Should().Be("No se llega a soldar");
        futura.EstaVigenteEn(Hoy.AddDays(10)).Should().BeFalse();
        futura.EstaVigenteEn(Hoy.AddDays(100)).Should().BeFalse();

        var empiezaHoy = ActividadDe(contrato, Hoy);
        FluentActions.Invoking(() => empiezaHoy.Anular(contrato, "Motivo", GestorCae, AhoraUtc))
            .Should().Throw<InvalidOperationException>("la que empieza hoy ya ha empezado: se cierra");
        FluentActions.Invoking(() => ActividadDe(contrato).Anular(contrato, "Motivo", GestorCae, AhoraUtc))
            .Should().Throw<InvalidOperationException>("sin primer día propio empezó con el contrato");
        empiezaHoy.CerradaEnUtc.Should().BeNull();
    }

    [Fact]
    public void Una_Actividad_con_primer_dia_propio_no_se_anade_con_dias_ya_vividos()
    {
        var contrato = ContratoYaEmpezado();
        FluentActions.Invoking(() => ActividadDe(contrato, Hoy.AddDays(-1))).Should().Throw<ArgumentException>();

        var desdeManana = ActividadDe(contrato, Manana);
        desdeManana.VigenteDesde.Should().Be(Manana);
        desdeManana.EstaVigenteEn(Hoy).Should().BeFalse("aún no ha empezado");
        desdeManana.EstaVigenteEn(Manana).Should().BeTrue();
        ActividadDe(contrato, Hoy).EstaVigenteEn(Hoy).Should().BeTrue();
    }

    [Fact]
    public void Una_Actividad_no_se_anade_con_primer_dia_anterior_al_inicio_de_su_contrato()
    {
        // Se rechaza, no se lleva al inicio del contrato: quien quiere que valga desde que empiece la añade sin primer día.
        var contrato = ContratoQueEmpieza(InicioEnEnero);

        FluentActions.Invoking(() => ActividadDe(contrato, Hoy))
            .Should().Throw<ArgumentException>("el contrato empieza en enero: hoy no vale nada en él");
        FluentActions.Invoking(() => ActividadDe(contrato, InicioEnEnero.AddDays(-1))).Should().Throw<ArgumentException>();

        var desdeElInicio = ActividadDe(contrato, InicioEnEnero);
        desdeElInicio.VigenteDesde.Should().Be(InicioEnEnero);
        desdeElInicio.PrimerDiaEfectivo(contrato).Should().Be(InicioEnEnero);
        desdeElInicio.Anular(contrato, "No se llega a empezar", GestorCae, AhoraUtc);
        desdeElInicio.EstaAnulada.Should().BeTrue("aún no ha empezado");
    }
}
