using CaeManager.Domain.Documentos;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Documentos;

/// <summary>
/// La regla única de bloqueo de acceso, evaluada POR CENTRO (decisión del propietario del producto, 2026-10-03, y su
/// corrección de la tarde): un documento bloqueante AUSENTE, o que ya no vale con las condiciones de ese Centro (vigencia
/// propia y tolerancia), bloquea por igual; «No caduca» y «Sin confirmar» (sin periodicidad del Centro) no bloquean.
/// Cada fila es una entrada de la tabla; el día de negocio es fijo para que los límites (vence hoy, último día de
/// tolerancia) sean exactos.
/// </summary>
public class ReglaBloqueoDeAccesoTests
{
    private static readonly DateOnly Hoy = new(2026, 10, 3);

    private static CondicionesDeAccesoDelCentro Cond(int? periodicidadMeses = null, int toleranciaDias = 0) => new(periodicidadMeses, toleranciaDias);

    private static DocumentoParaAcceso VenceHaceDias(int diasDesdeQueVencio, DateOnly? emision = null) =>
        new(VigenciaDocumento.VenceEl(Hoy.AddDays(-diasDesdeQueVencio)), emision ?? Hoy.AddYears(-1));

    [Fact]
    public void La_tolerancia_mensual_cubre_el_vencimiento_pero_no_una_acreditacion_pendiente()
    {
        var condiciones = Cond() with { ToleranciaMensualDias = 7 };
        var ultimoDia = ReglaBloqueoDeAcceso.Evaluar([VenceHaceDias(7)], condiciones, Hoy);

        ultimoDia.Situacion.Should().Be(SituacionDeRequisitoBloqueante.Cumplido);
        var pendiente = ReglaBloqueoDeAcceso.AplicarPendienteEnPlataforma(ultimoDia, EstadoAcreditacion.PendienteDeSubir);
        pendiente.Should().NotBeNull();
        pendiente!.Value.Situacion.Should().Be(SituacionDeRequisitoBloqueante.PendienteDeSubirAPlataforma);
        ReglaBloqueoDeAcceso.Evaluar([VenceHaceDias(8)], condiciones, Hoy).Situacion
            .Should().Be(SituacionDeRequisitoBloqueante.Vencido);
    }

    [Fact]
    public void La_tolerancia_del_Centro_no_se_suma_a_la_mensual()
    {
        var condiciones = Cond(toleranciaDias: 10) with { ToleranciaMensualDias = 7 };
        var documento = VenceHaceDias(8);
        var acceso = ReglaBloqueoDeAcceso.Evaluar([documento], condiciones, Hoy);
        acceso.EnToleranciaHasta.Should().Be(Hoy.AddDays(2));
        ReglaBloqueoDeAcceso.ValidoParaAcceder(documento, condiciones, Hoy.AddDays(3)).Should().BeFalse();
    }

    [Theory]
    [InlineData("Vencido ayer", -1, false)]
    [InlineData("Vencido hace un ano", -365, false)]
    [InlineData("Vence hoy (Urgente, valido hoy)", 0, true)]
    [InlineData("Vence manana (Urgente)", 1, true)]
    [InlineData("Vence en 20 dias (Proximo)", 20, true)]
    [InlineData("Vence en un ano (Vigente)", 365, true)]
    public void Con_tolerancia_0_solo_un_documento_con_fecha_anterior_a_hoy_deja_de_ser_valido(string caso, int diasHastaVencer, bool esperado)
    {
        var documento = new DocumentoParaAcceso(VigenciaDocumento.VenceEl(Hoy.AddDays(diasHastaVencer)), Hoy.AddYears(-2));

        ReglaBloqueoDeAcceso.ValidoParaAcceder(documento, Cond(), Hoy).Should().Be(esperado, caso);
    }

    [Theory]
    [InlineData(0, 0, true)]
    [InlineData(1, 0, false)]
    [InlineData(14, 15, true)]
    [InlineData(15, 15, true)]
    [InlineData(16, 15, false)]
    [InlineData(20, 15, false)]
    [InlineData(5, 5, true)]
    [InlineData(6, 5, false)]
    public void La_tolerancia_alarga_el_acceso_hasta_el_ultimo_dia_inclusive(int diasDesdeQueVencio, int toleranciaDias, bool valeParaAcceder)
    {
        ReglaBloqueoDeAcceso.ValidoParaAcceder(VenceHaceDias(diasDesdeQueVencio), Cond(toleranciaDias: toleranciaDias), Hoy)
            .Should().Be(valeParaAcceder);
    }

    [Fact]
    public void El_mismo_documento_vale_en_un_centro_y_no_en_otro_segun_su_tolerancia()
    {
        var documento = VenceHaceDias(10);

        ReglaBloqueoDeAcceso.ValidoParaAcceder(documento, Cond(toleranciaDias: 15), Hoy).Should().BeTrue("este Centro concede 15 dias");
        ReglaBloqueoDeAcceso.ValidoParaAcceder(documento, Cond(toleranciaDias: 0), Hoy).Should().BeFalse("este Centro no concede tolerancia");
    }

    [Fact]
    public void La_tolerancia_no_cambia_el_vencimiento_efectivo_solo_hasta_cuando_vale_para_acceder()
    {
        var documento = VenceHaceDias(10);

        ReglaBloqueoDeAcceso.VencimientoEfectivo(documento, null).Should().Be(Hoy.AddDays(-10));
        ReglaBloqueoDeAcceso.ValidoParaAccederHasta(documento, Cond(toleranciaDias: 15)).Should().Be(Hoy.AddDays(5));
    }

    [Fact]
    public void Una_periodicidad_especial_mas_larga_que_el_vencimiento_del_documento_no_lo_alarga()
    {
        // El documento vencio ayer. Que este Centro admita 36 meses desde la emision no lo hace valer mas de lo que dice.
        var documento = new DocumentoParaAcceso(VigenciaDocumento.VenceEl(Hoy.AddDays(-1)), Hoy.AddYears(-1));

        ReglaBloqueoDeAcceso.VencimientoEfectivo(documento, 36).Should().Be(Hoy.AddDays(-1));
        ReglaBloqueoDeAcceso.ValidoParaAcceder(documento, Cond(periodicidadMeses: 36), Hoy).Should().BeFalse("ya vencio por su propia fecha");
        ReglaBloqueoDeAcceso.Evaluar([documento], Cond(periodicidadMeses: 36), Hoy).Situacion.Should().Be(SituacionDeRequisitoBloqueante.Vencido);
    }

    [Theory]
    [InlineData("mas corta: manda la del Centro", 6, 6)]
    [InlineData("igual: las dos fechas coinciden", 12, 12)]
    [InlineData("mas larga: manda la del documento", 24, 12)]
    [InlineData("el Centro no impone ninguna: manda la del documento", null, 12)]
    public void El_vencimiento_efectivo_es_la_fecha_que_llega_antes(string caso, int? periodicidadMeses, int mesesEsperados)
    {
        var emision = new DateOnly(2026, 3, 15);
        var documento = new DocumentoParaAcceso(VigenciaDocumento.VenceEl(emision.AddMonths(12)), emision);

        ReglaBloqueoDeAcceso.VencimientoEfectivo(documento, periodicidadMeses).Should().Be(emision.AddMonths(mesesEsperados), caso);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(600)]
    public void Con_periodicidad_No_caduca_sigue_sin_vencer_y_Sin_confirmar_vence_por_emision_mas_meses(int periodicidadMeses)
    {
        var emision = Hoy.AddYears(-2);

        ReglaBloqueoDeAcceso.VencimientoEfectivo(new DocumentoParaAcceso(VigenciaDocumento.NoCaduca, emision), periodicidadMeses)
            .Should().BeNull();
        ReglaBloqueoDeAcceso.VencimientoEfectivo(new DocumentoParaAcceso(VigenciaDocumento.SinConfirmar, emision), periodicidadMeses)
            .Should().Be(emision.AddMonths(periodicidadMeses), "es la unica fecha que se conoce");
    }

    [Fact]
    public void La_tolerancia_se_suma_a_la_fecha_que_llega_antes()
    {
        // Emitido hace 14 meses y vencido por su fecha hace 10 dias: con 24 meses la tolerancia cuenta desde su propia fecha.
        var documento = new DocumentoParaAcceso(VigenciaDocumento.VenceEl(Hoy.AddDays(-10)), Hoy.AddMonths(-14));

        ReglaBloqueoDeAcceso.ValidoParaAccederHasta(documento, Cond(periodicidadMeses: 24, toleranciaDias: 15)).Should().Be(Hoy.AddDays(5));
        ReglaBloqueoDeAcceso.EnToleranciaHasta(documento, Cond(periodicidadMeses: 24, toleranciaDias: 15), Hoy).Should().Be(Hoy.AddDays(5));
        ReglaBloqueoDeAcceso.ValidoParaAcceder(documento, Cond(periodicidadMeses: 24, toleranciaDias: 9), Hoy).Should().BeFalse();
        // Con 12 meses el Centro lo adelanta a hace dos meses y la tolerancia se suma a esa fecha.
        ReglaBloqueoDeAcceso.ValidoParaAccederHasta(documento, Cond(periodicidadMeses: 12, toleranciaDias: 15))
            .Should().Be(Hoy.AddMonths(-14).AddMonths(12).AddDays(15));
    }

    [Fact]
    public void Una_periodicidad_especial_mas_corta_que_el_vencimiento_del_documento_tambien_manda()
    {
        var documento = new DocumentoParaAcceso(VigenciaDocumento.VenceEl(Hoy.AddYears(3)), Hoy.AddMonths(-13));

        ReglaBloqueoDeAcceso.ValidoParaAcceder(documento, Cond(), Hoy).Should().BeTrue();
        ReglaBloqueoDeAcceso.ValidoParaAcceder(documento, Cond(periodicidadMeses: 12), Hoy).Should().BeFalse("este Centro exige renovar cada 12 meses");
    }

    [Theory]
    [InlineData(0, 12, false)]
    [InlineData(15, 12, true)]
    public void La_tolerancia_se_suma_al_vencimiento_efectivo_con_periodicidad_especial(int toleranciaDias, int periodicidadMeses, bool valeParaAcceder)
    {
        // Emitido hace 12 meses y 10 dias: con 12 meses de periodicidad vencio hace 10 dias.
        var documento = new DocumentoParaAcceso(VigenciaDocumento.NoCaduca, Hoy.AddMonths(-12).AddDays(-10));

        // NoCaduca nunca vence, tenga el Centro la periodicidad que tenga.
        ReglaBloqueoDeAcceso.ValidoParaAcceder(documento, Cond(periodicidadMeses, toleranciaDias), Hoy).Should().BeTrue();

        var conFecha = new DocumentoParaAcceso(VigenciaDocumento.VenceEl(Hoy.AddYears(5)), Hoy.AddMonths(-12).AddDays(-10));
        ReglaBloqueoDeAcceso.ValidoParaAcceder(conFecha, Cond(periodicidadMeses, toleranciaDias), Hoy).Should().Be(valeParaAcceder);
    }

    [Fact]
    public void No_caduca_nunca_vence_ni_con_periodicidad_ni_con_tolerancia_0()
    {
        var documento = new DocumentoParaAcceso(VigenciaDocumento.NoCaduca, Hoy.AddYears(-30));

        ReglaBloqueoDeAcceso.VencimientoEfectivo(documento, 12).Should().BeNull();
        ReglaBloqueoDeAcceso.ValidoParaAcceder(documento, Cond(periodicidadMeses: 12), Hoy).Should().BeTrue();
        ReglaBloqueoDeAcceso.ValidoParaAcceder(documento, Cond(), Hoy).Should().BeTrue();
    }

    [Fact]
    public void Sin_confirmar_no_bloquea_si_el_centro_no_impone_periodicidad()
    {
        var documento = new DocumentoParaAcceso(VigenciaDocumento.SinConfirmar, Hoy.AddYears(-5));

        ReglaBloqueoDeAcceso.ValidoParaAcceder(documento, Cond(), Hoy).Should().BeTrue(
            "«Sin confirmar» no se decidio para el bloqueo: se conserva lo que ya hacia Mi trabajo");
        ReglaBloqueoDeAcceso.ValidoParaAcceder(new DocumentoParaAcceso(default, Hoy.AddYears(-5)), Cond(), Hoy).Should().BeTrue(
            "el valor por defecto del struct es «Sin confirmar»");
    }

    [Fact]
    public void Sin_confirmar_con_periodicidad_del_centro_vence_por_emision_mas_meses()
    {
        // Decision de la regla: sin vencimiento conocido del documento valen los meses del Centro, sin esperar a confirmarlo.
        var documento = new DocumentoParaAcceso(VigenciaDocumento.SinConfirmar, Hoy.AddMonths(-13));

        ReglaBloqueoDeAcceso.ValidoParaAcceder(documento, Cond(periodicidadMeses: 12), Hoy).Should().BeFalse();
        ReglaBloqueoDeAcceso.ValidoParaAcceder(documento, Cond(periodicidadMeses: 24), Hoy).Should().BeTrue();
    }

    [Theory]
    [InlineData(null, null, 0)]
    [InlineData(null, 10, 10)]
    [InlineData(5, 10, 5)]
    [InlineData(0, 10, 0)]
    [InlineData(20, null, 20)]
    public void La_tolerancia_que_rige_es_la_del_centro_si_la_personaliza_si_no_la_del_cliente_empresarial_si_no_0(
        int? delCentro, int? delClienteEmpresarial, int esperado)
    {
        ReglaBloqueoDeAcceso.ResolverToleranciaDias(delCentro, delClienteEmpresarial).Should().Be(esperado);
    }

    [Fact]
    public void Sin_ningun_documento_el_requisito_esta_ausente_y_bloquea()
    {
        var resultado = ReglaBloqueoDeAcceso.Evaluar([], Cond(toleranciaDias: 30), Hoy);

        resultado.Situacion.Should().Be(SituacionDeRequisitoBloqueante.Ausente);
        resultado.VencimientoEfectivo.Should().BeNull();
        ReglaBloqueoDeAcceso.Bloquea(resultado.Situacion).Should().BeTrue("la tolerancia no cubre lo que nunca existio");
    }

    [Fact]
    public void Con_solo_documentos_vencidos_y_agotada_la_tolerancia_el_requisito_esta_vencido_y_bloquea_igual_que_el_ausente()
    {
        var resultado = ReglaBloqueoDeAcceso.Evaluar([VenceHaceDias(20), VenceHaceDias(400)], Cond(toleranciaDias: 15), Hoy);

        resultado.Situacion.Should().Be(SituacionDeRequisitoBloqueante.Vencido);
        resultado.VencimientoEfectivo.Should().Be(Hoy.AddDays(-20), "el mas reciente de los vencidos");
        resultado.EnToleranciaHasta.Should().BeNull();
        ReglaBloqueoDeAcceso.Bloquea(resultado.Situacion).Should().BeTrue(
            "un vencido y un ausente bloquean de igual manera (decision del propietario del producto, 2026-10-03)");
    }

    [Fact]
    public void Un_vencido_dentro_de_la_tolerancia_cumple_el_requisito_y_expone_hasta_cuando()
    {
        var resultado = ReglaBloqueoDeAcceso.Evaluar([VenceHaceDias(10)], Cond(toleranciaDias: 15), Hoy);

        resultado.Situacion.Should().Be(SituacionDeRequisitoBloqueante.Cumplido);
        resultado.EnToleranciaHasta.Should().Be(Hoy.AddDays(5));
        ReglaBloqueoDeAcceso.Bloquea(resultado.Situacion).Should().BeFalse();
    }

    /// <summary>
    /// «En tolerancia» (vista con contexto de Centro): vencido, pero con la tolerancia aún sin agotar. Es la misma comparación que
    /// la decisión de acceso, así que cada fila se contrasta con <see cref="ReglaBloqueoDeAcceso.Evaluar"/>.
    /// </summary>
    [Theory]
    [InlineData("Venció ayer, tolerancia 0", 1, 0, false)]
    [InlineData("Venció ayer, tolerancia 1: hoy es el último día", 1, 1, true)]
    [InlineData("Venció hace 5, tolerancia 10", 5, 10, true)]
    [InlineData("Venció hace 5, tolerancia 5: hoy es el último día", 5, 5, true)]
    [InlineData("Venció hace 5, tolerancia 4: ayer fue el último", 5, 4, false)]
    [InlineData("Venció hace un año, tolerancia 15", 365, 15, false)]
    public void Un_vencido_esta_en_tolerancia_hasta_el_ultimo_dia_en_que_vale_para_acceder(string caso, int diasDesdeQueVencio, int toleranciaDias, bool enTolerancia)
    {
        var documento = VenceHaceDias(diasDesdeQueVencio);
        var condiciones = Cond(toleranciaDias: toleranciaDias);

        var hasta = ReglaBloqueoDeAcceso.EnToleranciaHasta(documento, condiciones, Hoy);

        hasta.Should().Be(enTolerancia ? Hoy.AddDays(-diasDesdeQueVencio + toleranciaDias) : null, caso);
        (hasta is not null).Should().Be(ReglaBloqueoDeAcceso.ValidoParaAcceder(documento, condiciones, Hoy), "es la misma decisión que el acceso (documento ya vencido)");
        ReglaBloqueoDeAcceso.Evaluar([documento], condiciones, Hoy).EnToleranciaHasta.Should().Be(hasta, "una sola comparación para la vista y el acceso");
    }

    [Fact]
    public void Lo_que_no_ha_vencido_o_no_vence_nunca_esta_en_tolerancia()
    {
        var condiciones = Cond(toleranciaDias: 30);

        ReglaBloqueoDeAcceso.EnToleranciaHasta(new DocumentoParaAcceso(VigenciaDocumento.VenceEl(Hoy), Hoy.AddYears(-1)), condiciones, Hoy)
            .Should().BeNull("vence hoy: aún no ha vencido, vale por sí mismo");
        ReglaBloqueoDeAcceso.EnToleranciaHasta(new DocumentoParaAcceso(VigenciaDocumento.VenceEl(Hoy.AddDays(40)), Hoy.AddYears(-1)), condiciones, Hoy)
            .Should().BeNull();
        ReglaBloqueoDeAcceso.EnToleranciaHasta(new DocumentoParaAcceso(VigenciaDocumento.NoCaduca, Hoy.AddYears(-1)), condiciones, Hoy)
            .Should().BeNull("«No caduca» nunca vence");
        ReglaBloqueoDeAcceso.EnToleranciaHasta(new DocumentoParaAcceso(VigenciaDocumento.SinConfirmar, Hoy.AddYears(-1)), condiciones, Hoy)
            .Should().BeNull("sin vigencia anotada no hay vencimiento del que contar la tolerancia");
    }

    [Fact]
    public void La_tolerancia_se_cuenta_desde_el_vencimiento_efectivo_del_Centro_no_desde_el_del_documento()
    {
        // Emitido hace 14 meses; el documento dice que vence dentro de un año, pero el Centro impone 12 meses: venció hace ~2 meses.
        var documento = new DocumentoParaAcceso(VigenciaDocumento.VenceEl(Hoy.AddYears(1)), Hoy.AddMonths(-14));
        var vencioEn = Hoy.AddMonths(-2);

        ReglaBloqueoDeAcceso.EnToleranciaHasta(documento, Cond(periodicidadMeses: 12, toleranciaDias: 90), Hoy)
            .Should().Be(vencioEn.AddDays(90));
        ReglaBloqueoDeAcceso.EnToleranciaHasta(documento, Cond(periodicidadMeses: 12, toleranciaDias: 10), Hoy)
            .Should().BeNull("la tolerancia de 10 días ya se agotó");
    }

    [Fact]
    public void Un_vencido_con_su_renovacion_valida_cumple_el_requisito_sin_estar_en_tolerancia()
    {
        var renovacion = new DocumentoParaAcceso(VigenciaDocumento.VenceEl(Hoy.AddDays(335)), Hoy.AddDays(-30));
        var resultado = ReglaBloqueoDeAcceso.Evaluar([VenceHaceDias(30), renovacion], Cond(toleranciaDias: 15), Hoy);

        resultado.Situacion.Should().Be(SituacionDeRequisitoBloqueante.Cumplido);
        resultado.EnToleranciaHasta.Should().BeNull("hay un documento valido sin necesidad de tolerancia");
    }

    [Fact]
    public void Una_fecha_centinela_o_una_periodicidad_desmesurada_no_lanzan_y_valen_para_siempre()
    {
        // Esta funcion corre en memoria sobre todos los documentos del Tenant: una fila rara no puede tirar Mi trabajo.
        var centinela = new DocumentoParaAcceso(VigenciaDocumento.VenceEl(DateOnly.MaxValue), Hoy.AddYears(-1));
        var emisionTardia = new DocumentoParaAcceso(VigenciaDocumento.VenceEl(Hoy), DateOnly.MaxValue);
        var normal = new DocumentoParaAcceso(VigenciaDocumento.VenceEl(Hoy), Hoy.AddYears(-1));
        var sinConfirmar = new DocumentoParaAcceso(VigenciaDocumento.SinConfirmar, Hoy.AddYears(-1));

        ReglaBloqueoDeAcceso.ValidoParaAcceder(centinela, Cond(toleranciaDias: 15), Hoy).Should().BeTrue();
        ReglaBloqueoDeAcceso.ValidoParaAccederHasta(centinela, Cond(toleranciaDias: 365)).Should().Be(DateOnly.MaxValue);
        ReglaBloqueoDeAcceso.ValidoParaAcceder(normal, Cond(periodicidadMeses: int.MaxValue), Hoy).Should().BeTrue();
        ReglaBloqueoDeAcceso.VencimientoEfectivo(normal, int.MaxValue).Should().Be(Hoy, "la periodicidad nunca alarga la fecha del documento");
        ReglaBloqueoDeAcceso.VencimientoEfectivo(sinConfirmar, int.MaxValue).Should().Be(DateOnly.MaxValue);
        ReglaBloqueoDeAcceso.ValidoParaAccederHasta(sinConfirmar, Cond(int.MaxValue, toleranciaDias: 365)).Should().Be(DateOnly.MaxValue);
        ReglaBloqueoDeAcceso.VencimientoEfectivo(centinela, 12).Should().Be(Hoy, "emitido hace un año: el Centro si lo acorta");
        ReglaBloqueoDeAcceso.ValidoParaAcceder(emisionTardia, Cond(periodicidadMeses: 12, toleranciaDias: 15), Hoy).Should().BeTrue();
        ReglaBloqueoDeAcceso.Evaluar([centinela, emisionTardia], Cond(periodicidadMeses: 12, toleranciaDias: 365), Hoy).Situacion
            .Should().Be(SituacionDeRequisitoBloqueante.Cumplido);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(15)]
    public void Un_documento_que_vence_hoy_no_esta_en_tolerancia_aunque_el_Centro_la_tenga(int toleranciaDias)
    {
        // Vencer hoy es seguir vigente: la tolerancia solo empieza el dia SIGUIENTE al vencimiento efectivo.
        var resultado = ReglaBloqueoDeAcceso.Evaluar([new DocumentoParaAcceso(VigenciaDocumento.VenceEl(Hoy), Hoy.AddYears(-1))], Cond(toleranciaDias: toleranciaDias), Hoy);

        resultado.Situacion.Should().Be(SituacionDeRequisitoBloqueante.Cumplido);
        resultado.EnToleranciaHasta.Should().BeNull();
        resultado.VencimientoEfectivo.Should().Be(Hoy);
    }

    [Theory]
    [InlineData("noCaduca")]
    [InlineData("sinConfirmar")]
    [InlineData("venceHoy")]
    public void Los_documentos_sin_fecha_o_que_vencen_hoy_cumplen_el_requisito(string caso)
    {
        VigenciaDocumento vigencia = caso switch
        {
            "noCaduca" => VigenciaDocumento.NoCaduca,
            "sinConfirmar" => VigenciaDocumento.SinConfirmar,
            _ => VigenciaDocumento.VenceEl(Hoy)
        };

        ReglaBloqueoDeAcceso.Evaluar([new DocumentoParaAcceso(vigencia, Hoy.AddYears(-1))], Cond(), Hoy).Situacion
            .Should().Be(SituacionDeRequisitoBloqueante.Cumplido);
    }

    [Theory]
    [InlineData(AmbitoAplicacion.Trabajador, true)]
    [InlineData(AmbitoAplicacion.Empresa, true)]
    [InlineData(AmbitoAplicacion.Cliente, false)]
    [InlineData(AmbitoAplicacion.Vehiculo, false)]
    [InlineData(AmbitoAplicacion.Proyecto, false)]
    public void Solo_los_tipos_de_Trabajador_y_de_Empresa_tienen_sujeto_del_bloqueo(AmbitoAplicacion ambito, bool puede)
    {
        ReglaBloqueoDeAcceso.AmbitoPuedeBloquear(ambito).Should().Be(puede);
    }

    // ── Pendiente en la plataforma (decisión del propietario del 2026-10-10, corregida el mismo día) ──────────────
    // Bloquea SOLO si el Centro marca el tipo con BloqueaAcceso: sin la marca no hay requisito bloqueante evaluado
    // (null) y el pendiente no bloquea a nadie.

    private static readonly ResultadoDeRequisito CumplidoVigente = new(SituacionDeRequisitoBloqueante.Cumplido, Hoy.AddYears(1), null);

    [Theory]
    [InlineData(EstadoAcreditacion.PendienteDeSubir, SituacionDeRequisitoBloqueante.PendienteDeSubirAPlataforma)]
    [InlineData(EstadoAcreditacion.Subida, SituacionDeRequisitoBloqueante.SinValidarEnPlataforma)]
    public void Un_RNT_bloqueante_cumplido_pero_pendiente_en_la_plataforma_bloquea_y_dice_que_le_falta(
        EstadoAcreditacion estado, SituacionDeRequisitoBloqueante esperada)
    {
        var resultado = ReglaBloqueoDeAcceso.AplicarPendienteEnPlataforma(CumplidoVigente, estado);

        resultado.Should().NotBeNull("el Centro marca el tipo como bloqueante: hay requisito al que aplicarle el pendiente");
        resultado!.Value.Situacion.Should().Be(esperada);
        ReglaBloqueoDeAcceso.Bloquea(resultado.Value.Situacion).Should().BeTrue();
        ReglaBloqueoDeAcceso.EsPendienteEnPlataforma(resultado.Value.Situacion).Should().BeTrue();
        resultado.Value.EnToleranciaHasta.Should().BeNull("el pendiente no tiene tolerancia");
        resultado.Value.VencimientoEfectivo.Should().Be(CumplidoVigente.VencimientoEfectivo);
    }

    [Theory]
    [InlineData(EstadoAcreditacion.PendienteDeSubir)]
    [InlineData(EstadoAcreditacion.Subida)]
    public void Una_ISO_opcional_pendiente_en_la_plataforma_no_bloquea_porque_el_Centro_no_la_marca_bloqueante(EstadoAcreditacion estado)
    {
        ReglaBloqueoDeAcceso.AplicarPendienteEnPlataforma(requisitoBloqueante: null, estado)
            .Should().BeNull("sin BloqueaAcceso en el Centro no hay requisito bloqueante y el pendiente no bloquea a nadie");
    }

    [Theory]
    [InlineData(EstadoAcreditacion.PendienteDeSubir)]
    [InlineData(EstadoAcreditacion.Subida)]
    public void Un_requisito_que_solo_cumple_por_la_tolerancia_del_Centro_no_se_vuelve_pendiente(EstadoAcreditacion estado)
    {
        // Cumplido «gracias a la tolerancia»: el documento ya venció en este Centro (ReglaPendienteEnPlataforma.CuentaEnElCentro
        // no lo cuenta como pendiente). La regla se defiende sola de un llamador que no lo haya comprobado.
        var enTolerancia = new ResultadoDeRequisito(SituacionDeRequisitoBloqueante.Cumplido, Hoy.AddDays(-5), Hoy.AddDays(10));

        ReglaBloqueoDeAcceso.AplicarPendienteEnPlataforma(enTolerancia, estado)
            .Should().BeNull("un documento vencido que solo vale por la tolerancia es causa más grave y no es un Pendiente");
        ReglaBloqueoDeAcceso.AplicarPendienteEnPlataforma(CumplidoVigente, estado)
            .Should().NotBeNull("control positivo: sin tolerancia el mismo cumplido sí pasa a pendiente");
    }

    [Theory]
    [InlineData(SituacionDeRequisitoBloqueante.Ausente)]
    [InlineData(SituacionDeRequisitoBloqueante.Vencido)]
    public void Un_requisito_ausente_o_vencido_conserva_su_causa_mas_grave_aunque_haya_un_pendiente(SituacionDeRequisitoBloqueante grave)
    {
        var requisito = new ResultadoDeRequisito(grave, null, null);

        ReglaBloqueoDeAcceso.AplicarPendienteEnPlataforma(requisito, EstadoAcreditacion.PendienteDeSubir)
            .Should().Be(requisito);
    }

    [Fact]
    public void Un_documento_en_tolerancia_no_llega_como_pendiente_a_la_regla_de_bloqueo()
    {
        // AplicarPendienteEnPlataforma solo recibe pendientes que ya pasaron ReglaPendienteEnPlataforma.CuentaEnElCentro, que
        // excluye En tolerancia, Vencido y Ausente: esos ya son causa más grave y no se rotulan como Pendiente.
        var enTolerancia = ReglaBloqueoDeAcceso.Evaluar([VenceHaceDias(10)], Cond(toleranciaDias: 15), Hoy);
        var vencido = ReglaBloqueoDeAcceso.Evaluar([VenceHaceDias(10)], Cond(), Hoy);
        var ausente = ReglaBloqueoDeAcceso.Evaluar([], Cond(), Hoy);
        var sinConfirmar = ReglaBloqueoDeAcceso.Evaluar([new DocumentoParaAcceso(VigenciaDocumento.SinConfirmar, Hoy.AddYears(-1))], Cond(), Hoy);

        enTolerancia.EnToleranciaHasta.Should().NotBeNull("control: sí está en tolerancia");
        ReglaPendienteEnPlataforma.CuentaEnElCentro(EstadoAcreditacion.PendienteDeSubir, enTolerancia).Should().BeFalse();
        ReglaPendienteEnPlataforma.CuentaEnElCentro(EstadoAcreditacion.PendienteDeSubir, vencido).Should().BeFalse();
        ReglaPendienteEnPlataforma.CuentaEnElCentro(EstadoAcreditacion.PendienteDeSubir, ausente).Should().BeFalse();
        ReglaPendienteEnPlataforma.CuentaEnElCentro(EstadoAcreditacion.PendienteDeSubir, sinConfirmar).Should().BeTrue();
    }

    [Theory]
    [InlineData(EstadoAcreditacion.Aceptada)]
    [InlineData(EstadoAcreditacion.NoRequerida)]
    [InlineData(EstadoAcreditacion.Rechazada)]
    public void Una_acreditacion_validada_no_requerida_o_rechazada_no_es_un_pendiente(EstadoAcreditacion estado)
    {
        // Rechazada no es Pendiente: es causa propia del Centro (D-7, CalculoEstadoCentroService), no de esta regla.
        ReglaBloqueoDeAcceso.AplicarPendienteEnPlataforma(CumplidoVigente, estado).Should().Be(CumplidoVigente);
    }

    [Fact]
    public void Cada_situacion_del_enum_esta_decidida()
    {
        // Una situación nueva hay que decidirla en Bloquea, en EsPendienteEnPlataforma y en TextoBloqueoDeAcceso (Web).
        Enum.GetValues<SituacionDeRequisitoBloqueante>().Where(s => !ReglaBloqueoDeAcceso.Bloquea(s))
            .Should().Equal(SituacionDeRequisitoBloqueante.Cumplido);
        Enum.GetValues<SituacionDeRequisitoBloqueante>().Where(ReglaBloqueoDeAcceso.EsPendienteEnPlataforma).Should().Equal(
            SituacionDeRequisitoBloqueante.PendienteDeSubirAPlataforma, SituacionDeRequisitoBloqueante.SinValidarEnPlataforma);
    }

    [Fact]
    public void Cada_ambito_del_enum_esta_decidido_en_la_tabla()
    {
        // Un ambito nuevo hay que decidirlo en AmbitoPuedeBloquear Y en la tabla de arriba.
        Enum.GetValues<AmbitoAplicacion>().Should().BeEquivalentTo(
        [
            AmbitoAplicacion.Trabajador, AmbitoAplicacion.Cliente, AmbitoAplicacion.Empresa,
            AmbitoAplicacion.Vehiculo, AmbitoAplicacion.Proyecto
        ]);
    }
}
