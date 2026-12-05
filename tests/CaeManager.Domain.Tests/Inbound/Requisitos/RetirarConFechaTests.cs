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

        ajuste.Anular("  Ya no hace falta  ", GestorCae, AhoraUtc, Hoy);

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
        var antes = Modificacion(Requisito(), Hoy);

        FluentActions.Invoking(() => hoy.Anular("Motivo", GestorCae, AhoraUtc, Hoy))
            .Should().Throw<InvalidOperationException>("el que empieza hoy ya ha empezado");
        FluentActions.Invoking(() => antes.Anular("Motivo", GestorCae, AhoraUtc, Hoy.AddDays(3)))
            .Should().Throw<InvalidOperationException>();
        hoy.AnuladoEnUtc.Should().BeNull();
        hoy.EstaVigente(Hoy).Should().BeTrue();
    }

    [Fact]
    public void Se_anula_una_sola_vez_y_lo_anulado_ya_no_cambia()
    {
        var requisito = Requisito();
        var ajuste = Modificacion(requisito, Manana);
        ajuste.Anular("Ya no hace falta", GestorCae, AhoraUtc, Hoy);

        FluentActions.Invoking(() => ajuste.Anular("Otra vez", GestorCae, AhoraUtc, Hoy)).Should().Throw<InvalidOperationException>();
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

        FluentActions.Invoking(() => ajuste.Anular(motivo, GestorCae, AhoraUtc, Hoy)).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => ajuste.Anular(new string('x', AjusteRequisitoContrato.LongitudMaximaMotivoAnulacion + 1), GestorCae, AhoraUtc, Hoy))
            .Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => ajuste.Anular("Motivo", Guid.Empty, AhoraUtc, Hoy)).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => ajuste.Anular("Motivo", GestorCae, DateTime.SpecifyKind(AhoraUtc, DateTimeKind.Unspecified), Hoy))
            .Should().Throw<ArgumentException>();
        ajuste.AnuladoEnUtc.Should().BeNull();

        ajuste.Anular(new string('x', AjusteRequisitoContrato.LongitudMaximaMotivoAnulacion), GestorCae, AhoraUtc, Hoy);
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
        anulado.Anular("Ya no hace falta", GestorCae, AhoraUtc.AddDays(-1), Hoy.AddDays(-1));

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
        anulado.Anular("Ya no hace falta", GestorCae, AhoraUtc.AddDays(-1), Hoy.AddDays(-1));

        ResolucionRequisitosPorCapas.Resolver([], Contrato, "ES", [], [], [anulado], EntidadRequisito.Trabajador, null, null, Hoy)
            .Should().BeEmpty("un «Incluir» anulado no añade ningún nivel");
    }

    // ---- Actividades del contrato (D-2) ----

    private static ActividadContrato Actividad(DateOnly? desde = null) => desde is { } dia
        ? ActividadContrato.Anadir(Contrato, new ActividadCatalogo("soldadura", "Soldadura"), Autor, dia, Hoy)
        : ActividadContrato.Anadir(Contrato, new ActividadCatalogo("soldadura", "Soldadura"), Autor);

    private static ContratoAcceso ContratoQueEmpieza(DateOnly inicio) =>
        ContratoAcceso.Crear(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), inicio, null, null);

    private static ActividadContrato ActividadDe(ContratoAcceso contrato) =>
        ActividadContrato.Anadir(contrato.Id, new ActividadCatalogo("soldadura", "Soldadura"), Autor);

    [Fact]
    public void Una_Actividad_se_cierra_con_ultimo_dia_de_hoy_o_futuro_y_vale_hasta_ese_dia()
    {
        var actividad = Actividad();

        actividad.Cerrar(Hoy.AddDays(7), "  Acaba la soldadura  ", GestorCae, AhoraUtc, Hoy);

        actividad.VigenteHasta.Should().Be(Hoy.AddDays(7));
        actividad.CerradaEnUtc.Should().Be(AhoraUtc);
        actividad.CerradaPorUsuarioId.Should().Be(GestorCae);
        actividad.MotivoCierre.Should().Be("Acaba la soldadura");
        actividad.EstaAnulada.Should().BeFalse();
        actividad.EstaVigenteEn(Hoy.AddYears(-5)).Should().BeTrue("sin primer día vale desde el inicio del contrato");
        actividad.EstaVigenteEn(Hoy.AddDays(7)).Should().BeTrue("el último día es inclusivo");
        actividad.EstaVigenteEn(Hoy.AddDays(8)).Should().BeFalse();

        var hoy = Actividad();
        hoy.Cerrar(Hoy, "Acaba hoy", GestorCae, AhoraUtc, Hoy);
        hoy.EstaVigenteEn(Hoy).Should().BeTrue();
        hoy.EstaVigenteEn(Manana).Should().BeFalse();
    }

    [Fact]
    public void Una_Actividad_no_se_cierra_con_fecha_pasada_ni_antes_de_su_primer_dia()
    {
        var actividad = Actividad();
        FluentActions.Invoking(() => actividad.Cerrar(Hoy.AddDays(-1), "Motivo", GestorCae, AhoraUtc, Hoy))
            .Should().Throw<ArgumentException>("D-2: nunca con fecha pasada");
        actividad.CerradaEnUtc.Should().BeNull();

        var futura = Actividad(Hoy.AddDays(10));
        FluentActions.Invoking(() => futura.Cerrar(Hoy.AddDays(9), "Motivo", GestorCae, AhoraUtc, Hoy))
            .Should().Throw<ArgumentException>();
        futura.Cerrar(Hoy.AddDays(10), "Un solo día", GestorCae, AhoraUtc, Hoy);
        futura.EstaVigenteEn(Hoy.AddDays(10)).Should().BeTrue();
        futura.EstaVigenteEn(Hoy.AddDays(9)).Should().BeFalse();
    }

    [Fact]
    public void Una_Actividad_se_cierra_una_sola_vez()
    {
        var contrato = ContratoQueEmpieza(Hoy.AddDays(30));
        var actividad = ActividadDe(contrato);
        actividad.Cerrar(Hoy.AddDays(40), "Acaba la soldadura", GestorCae, AhoraUtc, Hoy);

        FluentActions.Invoking(() => actividad.Cerrar(Hoy.AddDays(50), "Otra vez", GestorCae, AhoraUtc, Hoy))
            .Should().Throw<InvalidOperationException>();
        FluentActions.Invoking(() => actividad.Anular(contrato, "Otra vez", GestorCae, AhoraUtc, Hoy))
            .Should().Throw<InvalidOperationException>("anular también es cerrar, y el cierre se escribe una vez");
        FluentActions.Invoking(() => ActividadDe(contrato).Anular(ContratoQueEmpieza(Hoy.AddDays(30)), "Motivo", GestorCae, AhoraUtc, Hoy))
            .Should().Throw<ArgumentException>("el contrato no es el de la Actividad");
        actividad.VigenteHasta.Should().Be(Hoy.AddDays(40));
        actividad.MotivoCierre.Should().Be("Acaba la soldadura");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Cerrar_exige_motivo_de_como_mucho_500_caracteres_y_quien_cierra(string motivo)
    {
        var actividad = Actividad();

        FluentActions.Invoking(() => actividad.Cerrar(Hoy, motivo, GestorCae, AhoraUtc, Hoy)).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => actividad.Cerrar(Hoy, new string('x', ActividadContrato.LongitudMaximaMotivoCierre + 1), GestorCae, AhoraUtc, Hoy))
            .Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => actividad.Cerrar(Hoy, "Motivo", Guid.Empty, AhoraUtc, Hoy)).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => actividad.Cerrar(Hoy, "Motivo", GestorCae, DateTime.SpecifyKind(AhoraUtc, DateTimeKind.Local), Hoy))
            .Should().Throw<ArgumentException>();
        actividad.CerradaEnUtc.Should().BeNull();
        actividad.VigenteHasta.Should().BeNull();
    }

    [Fact]
    public void Solo_se_anula_una_Actividad_que_aun_no_ha_empezado_y_anulada_no_vale_ningun_dia()
    {
        var contrato = ContratoQueEmpieza(Hoy.AddDays(-30));
        var futura = ActividadContrato.Anadir(contrato.Id, new ActividadCatalogo("pintura", "Pintura"), Autor, Hoy.AddDays(10), Hoy);

        futura.Anular(contrato, "No se llega a pintar", GestorCae, AhoraUtc, Hoy);

        futura.EstaAnulada.Should().BeTrue();
        futura.VigenteHasta.Should().BeNull("anular es cerrar sin último día");
        futura.CerradaEnUtc.Should().Be(AhoraUtc);
        futura.MotivoCierre.Should().Be("No se llega a pintar");
        futura.EstaVigenteEn(Hoy.AddDays(10)).Should().BeFalse();
        futura.EstaVigenteEn(Hoy.AddDays(100)).Should().BeFalse();

        var empiezaHoy = ActividadContrato.Anadir(contrato.Id, new ActividadCatalogo("pintura", "Pintura"), Autor, Hoy, Hoy);
        FluentActions.Invoking(() => empiezaHoy.Anular(contrato, "Motivo", GestorCae, AhoraUtc, Hoy))
            .Should().Throw<InvalidOperationException>("la que empieza hoy ya ha empezado: se cierra");
        FluentActions.Invoking(() => ActividadDe(contrato).Anular(contrato, "Motivo", GestorCae, AhoraUtc, Hoy))
            .Should().Throw<InvalidOperationException>("sin primer día propio empezó con el contrato");
        empiezaHoy.CerradaEnUtc.Should().BeNull();
    }

    [Fact]
    public void Sin_primer_dia_propio_una_Actividad_de_un_contrato_que_aun_no_empieza_se_anula()
    {
        var contrato = ContratoQueEmpieza(Hoy.AddDays(15));
        var actividad = ActividadDe(contrato);

        actividad.Anular(contrato, "El contrato cambia de alcance", GestorCae, AhoraUtc, Hoy);

        actividad.EstaAnulada.Should().BeTrue();
        actividad.EstaVigenteEn(Hoy.AddDays(15)).Should().BeFalse();
    }

    [Fact]
    public void Una_Actividad_con_primer_dia_propio_no_se_anade_con_dias_ya_vividos()
    {
        FluentActions.Invoking(() => Actividad(Hoy.AddDays(-1))).Should().Throw<ArgumentException>();

        var desdeManana = Actividad(Manana);
        desdeManana.VigenteDesde.Should().Be(Manana);
        desdeManana.EstaVigenteEn(Hoy).Should().BeFalse("aún no ha empezado");
        desdeManana.EstaVigenteEn(Manana).Should().BeTrue();
        Actividad(Hoy).EstaVigenteEn(Hoy).Should().BeTrue();
    }
}
