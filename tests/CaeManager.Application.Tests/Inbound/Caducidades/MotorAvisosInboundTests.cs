using CaeManager.Application.Inbound.Caducidades;
using CaeManager.Application.Inbound.ContratosAcceso.Informes;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.Configuracion;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using FluentAssertions;

namespace CaeManager.Application.Tests.Inbound.Caducidades;

public class MotorAvisosInboundTests
{
    private static readonly DateOnly Lunes = new(2026, 3, 23);
    private static readonly DateOnly Alta = Lunes.AddDays(-60);
    private static readonly Guid Grupo = Guid.NewGuid();
    private static readonly HashSet<ClaveAvisoInbound> SinAvisos = [];

    private static HechoParaAvisoInbound VenceEn(int dias) =>
        new(Guid.NewGuid(), EstadoParaAvisoInbound.Vigente, Lunes.AddDays(-60), false, Lunes.AddDays(dias));

    private static ReglaAvisoInbound Propia(PautaAvisoInbound pauta) =>
        ReglaAvisoInbound.Propia(Guid.NewGuid(), "Aviso propio", pauta, Alta);

    [Fact]
    public void GestoresCaeInternos_solo_incluye_Gestores_CAE_del_propio_Tenant_TCE()
    {
        var tenantTce = Guid.NewGuid();
        var tenantDelOperadorCaeExterno = Guid.NewGuid();
        new GrupoDestinoAvisoInbound().Destino.Should().Be("GestoresCaeInternos");
        GrupoDestinoAvisoInbound.IncluyeGestorCae(tenantTce, tenantTce).Should().BeTrue();
        GrupoDestinoAvisoInbound.IncluyeGestorCae(tenantTce, tenantDelOperadorCaeExterno).Should().BeFalse();
    }

    [Fact]
    public void Cada_Centro_cuenta_desde_su_alta_sin_reiniciar_los_demas_ni_recuperar_un_resumen_anterior()
    {
        var antiguo = Guid.NewGuid();
        var nuevo = Guid.NewGuid();
        var martes = Lunes.AddDays(1);
        var carga = ReglaAvisoTenantInbound.Propia("Carga", PautaAvisoInbound.DocumentoNuevo(), Alta, todosLosCentros: true);
        var resumen = ReglaAvisoTenantInbound.DeSerieIniciales(Alta).Single(r => r.DiaResumen != null);
        foreach (var regla in new[] { carga, resumen })
        {
            var visibles = new HashSet<Guid> { antiguo, nuevo };
            regla.EditarCentrosVisibles(false, [antiguo], visibles, Alta, visibilidadCompleta: true);
            regla.EditarCentrosVisibles(false, [antiguo, nuevo], visibles, martes, visibilidadCompleta: true);
            regla.ActivaDesde.Should().Be(Alta);
        }

        var reglas = new[] { carga.ParaMotor(), resumen.ParaMotor() };
        var previo = new HechoParaAvisoInbound(Guid.NewGuid(), EstadoParaAvisoInbound.PendienteDeValidar,
            Lunes, false, CentroId: nuevo);
        var actual = previo with { HechoId = Guid.NewGuid(), Desde = martes };
        MotorAvisosInbound.Evaluar(martes, Grupo, reglas, [previo, actual], SinAvisos, Lunes.AddDays(-1))
            .Should().ContainSingle().Which.Clave.Should().Be(new ClaveAvisoInbound(Grupo, carga.Id, actual.HechoId, martes));
        MotorAvisosInbound.Evaluar(martes, Grupo, reglas, [previo with { CentroId = antiguo }], SinAvisos, Lunes.AddDays(-1))
            .Select(a => a.Clave).Should().BeEquivalentTo(new[]
            {
                new ClaveAvisoInbound(Grupo, carga.Id, previo.HechoId, Lunes),
                new ClaveAvisoInbound(Grupo, resumen.Id, null, Lunes),
            });
        MotorAvisosInbound.Evaluar(martes, Grupo, reglas,
            [actual with { CentroId = null }, actual with { CentroId = Guid.NewGuid() }], SinAvisos).Should().BeEmpty();
    }

    [Theory]
    [InlineData(31, null)]
    [InlineData(30, 30)]
    [InlineData(29, 30)]
    [InlineData(16, 30)]
    [InlineData(15, 15)]
    [InlineData(14, 15)]
    [InlineData(8, 15)]
    [InlineData(7, 7)]
    [InlineData(6, 7)]
    [InlineData(1, 7)]
    [InlineData(0, null)]
    [InlineData(-1, null)]
    public void Las_olas_de_serie_recuperan_solo_la_mas_proxima(int dias, int? umbral)
    {
        var reglas = OlasAvisoVencimientoInbound.Dias
            .Select(d => ReglaAvisoInbound.VencimientoDeSerie(Guid.NewGuid(), d, Alta)).ToArray();
        var hecho = VenceEn(dias);
        var avisos = MotorAvisosInbound.Evaluar(Lunes, Grupo, reglas, [hecho], SinAvisos);

        if (umbral is not { } ola)
        {
            avisos.Should().BeEmpty();
            return;
        }

        var regla = reglas.Single(r => r.Pauta.DiasUmbral == ola);
        avisos.Should().ContainSingle().Which.Clave.Should()
            .Be(new ClaveAvisoInbound(Grupo, regla.Id, hecho.HechoId, Lunes.AddDays(dias - ola)));
    }

    [Fact]
    public void El_resumen_incluye_vencimientos_a_treinta_dias_y_excluye_los_de_treinta_y_uno()
    {
        var resumen = ReglaAvisoInbound.ResumenDeSerie(Guid.NewGuid(), Alta);
        MotorAvisosInbound.Evaluar(Lunes, Grupo, [resumen], [VenceEn(30)], SinAvisos).Should().ContainSingle();
        MotorAvisosInbound.Evaluar(Lunes, Grupo, [resumen], [VenceEn(31)], SinAvisos).Should().BeEmpty();
    }

    [Fact]
    public void Con_vencimiento_pasado_solo_entra_en_el_resumen_el_vencido_y_no_el_vigente()
    {
        var resumen = ReglaAvisoInbound.ResumenDeSerie(Guid.NewGuid(), Alta);
        var vigente = VenceEn(-1);
        var vencido = vigente with { Estado = EstadoParaAvisoInbound.Vencido };
        MotorAvisosInbound.Evaluar(Lunes, Grupo, [resumen], [vigente], SinAvisos).Should().BeEmpty();
        MotorAvisosInbound.Evaluar(Lunes, Grupo, [resumen], [vencido], SinAvisos).Should().ContainSingle();
        MotorAvisosInbound.Evaluar(Lunes, Grupo, [resumen], [vencido with { Vencimiento = Lunes }], SinAvisos)
            .Should().BeEmpty();
    }

    [Fact]
    public void Un_hecho_con_desde_futuro_no_genera_aviso_ni_resumen()
    {
        var carga = Propia(PautaAvisoInbound.DocumentoNuevo());
        var resumen = ReglaAvisoInbound.ResumenDeSerie(Guid.NewGuid(), Alta);
        var hecho = new HechoParaAvisoInbound(Guid.NewGuid(), EstadoParaAvisoInbound.PendienteDeValidar, Lunes.AddDays(1), false);
        MotorAvisosInbound.Evaluar(Lunes, Grupo, [carga, resumen], [hecho], SinAvisos).Should().BeEmpty();
        MotorAvisosInbound.Evaluar(Lunes, Grupo, [carga, resumen], [hecho with { Desde = Lunes }], SinAvisos)
            .Should().HaveCount(2);
    }

    [Fact]
    public void Tras_varias_semanas_perdidas_solo_se_recupera_el_ultimo_lunes()
    {
        var resumen = ReglaAvisoInbound.ResumenDeSerie(Guid.NewGuid(), Alta);
        var martes = Lunes.AddDays(1);
        var hecho = VenceEn(7);
        MotorAvisosInbound.Evaluar(martes, Grupo, [resumen], [hecho], SinAvisos, Lunes.AddDays(-28))
            .Should().ContainSingle().Which.Clave.DiaPrevisto.Should().Be(Lunes);
    }

    [Fact]
    public void Sin_pasada_anterior_no_hay_resumen_fuera_del_dia_configurado()
    {
        var resumen = ReglaAvisoInbound.ResumenDeSerie(Guid.NewGuid(), Alta);
        MotorAvisosInbound.Evaluar(Lunes.AddDays(1), Grupo, [resumen], [VenceEn(7)], SinAvisos, ultimaPasada: null)
            .Should().BeEmpty();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void El_resumen_del_lunes_de_alta_se_programa_el_lunes_o_se_recupera_el_martes(int diasDespues)
    {
        var resumen = ReglaAvisoInbound.ResumenDeSerie(Guid.NewGuid(), Lunes);
        var hoy = Lunes.AddDays(diasDespues);
        MotorAvisosInbound.Evaluar(hoy, Grupo, [resumen], [VenceEn(7)], SinAvisos, Lunes.AddDays(-1))
            .Should().ContainSingle().Which.Clave.Should().Be(new ClaveAvisoInbound(Grupo, resumen.Id, null, Lunes));
    }

    [Fact]
    public void El_cambio_de_grupo_genera_claves_distintas_para_el_aviso_individual_y_el_resumen()
    {
        var regla = Propia(PautaAvisoInbound.Vencimiento(7));
        var resumen = ReglaAvisoInbound.ResumenDeSerie(Guid.NewGuid(), Alta);
        var hecho = VenceEn(7);
        var avisos = MotorAvisosInbound.Evaluar(Lunes, Grupo, [regla, resumen], [hecho], SinAvisos);
        var claves = avisos.Select(a => a.Clave).ToHashSet();

        var otro = Guid.NewGuid();
        MotorAvisosInbound.Evaluar(Lunes, otro, [regla, resumen], [hecho], claves).Select(a => a.Clave)
            .Should().BeEquivalentTo(new[]
            {
                new ClaveAvisoInbound(otro, regla.Id, hecho.HechoId, Lunes),
                new ClaveAvisoInbound(otro, resumen.Id, null, Lunes),
            });
    }

    [Theory]
    [InlineData(EstadoParaAvisoInbound.Vencido)]
    [InlineData(EstadoParaAvisoInbound.EnTolerancia)]
    public void El_umbral_cero_perdido_se_recupera_una_vez_con_la_fecha_del_vencimiento(EstadoParaAvisoInbound estado)
    {
        var cero = Propia(PautaAvisoInbound.Vencimiento(0, 1));
        var previa = Propia(PautaAvisoInbound.Vencimiento(7));
        var hoy = Lunes.AddDays(3);
        var hecho = new HechoParaAvisoInbound(Guid.NewGuid(), estado, Lunes.AddDays(1), false, Lunes,
            estado == EstadoParaAvisoInbound.EnTolerancia ? hoy : null);
        var anterior = Lunes.AddDays(-1);
        var avisos = MotorAvisosInbound.Evaluar(hoy, Grupo, [cero, previa], [hecho], SinAvisos, anterior);
        var clave = avisos.Should().ContainSingle().Which.Clave;
        clave.Should().Be(new ClaveAvisoInbound(Grupo, cero.Id, hecho.HechoId, Lunes));
        HashSet<ClaveAvisoInbound> claves = [clave];
        MotorAvisosInbound.Evaluar(hoy, Grupo, [cero], [hecho], claves, anterior).Should().BeEmpty();
        MotorAvisosInbound.Evaluar(hoy, Grupo, [cero], [hecho], SinAvisos, Lunes).Should().BeEmpty();
    }

    [Fact]
    public void Sin_pasada_anterior_solo_se_recupera_una_vez_el_umbral_cero_activo_al_vencer()
    {
        var martes = Lunes.AddDays(1);
        var pauta = PautaAvisoInbound.Vencimiento(0);
        var activa = ReglaAvisoInbound.Propia(Guid.NewGuid(), "Activa al vencer", pauta, Lunes);
        var posterior = ReglaAvisoInbound.Propia(Guid.NewGuid(), "Alta posterior", pauta, martes);
        ReglaAvisoInbound[] reglas = [activa, posterior];
        var hecho = new HechoParaAvisoInbound(Guid.NewGuid(), EstadoParaAvisoInbound.Vencido, martes, false, Lunes);
        var avisos = MotorAvisosInbound.Evaluar(martes, Grupo, reglas, [hecho], SinAvisos, ultimaPasada: null);
        var clave = avisos.Should().ContainSingle().Which.Clave;
        clave.Should().Be(new ClaveAvisoInbound(Grupo, activa.Id, hecho.HechoId, Lunes));
        HashSet<ClaveAvisoInbound> claves = [clave];
        MotorAvisosInbound.Evaluar(martes, Grupo, reglas, [hecho], claves, ultimaPasada: null).Should().BeEmpty();
    }

    [Fact]
    public void El_umbral_propio_de_diez_dias_se_recupera_una_vez_aunque_se_repita_la_pasada()
    {
        var regla = Propia(PautaAvisoInbound.Vencimiento(10));
        var hecho = VenceEn(10);
        MotorAvisosInbound.Evaluar(Lunes.AddDays(-1), Grupo, [regla], [hecho], SinAvisos).Should().BeEmpty();
        var puntual = MotorAvisosInbound.Evaluar(Lunes, Grupo, [regla], [hecho], SinAvisos).Single();
        puntual.Clave.DiaPrevisto.Should().Be(Lunes);
        var tarde = MotorAvisosInbound.Evaluar(Lunes.AddDays(2), Grupo, [regla], [hecho, hecho], SinAvisos);
        tarde.Should().Equal(puntual);
        var programados = tarde.Select(a => a.Clave).ToHashSet();
        MotorAvisosInbound.Evaluar(Lunes.AddDays(3), Grupo, [regla], [hecho], programados).Should().BeEmpty();
        MotorAvisosInbound.Evaluar(Lunes, Grupo, [regla.CambiarEstado(false, Lunes)], [hecho], SinAvisos).Should().BeEmpty();
    }

    [Fact]
    public void El_alta_descarta_el_documento_y_el_resumen_anteriores_pero_incluye_el_dia_del_alta()
    {
        var martes = Lunes.AddDays(1);
        var carga = ReglaAvisoInbound.Propia(Guid.NewGuid(), "Carga", PautaAvisoInbound.DocumentoNuevo(), martes);
        var resumen = ReglaAvisoInbound.ResumenDeSerie(Guid.NewGuid(), martes);
        var antiguo = new HechoParaAvisoInbound(Guid.NewGuid(), EstadoParaAvisoInbound.PendienteDeValidar, Lunes, false);
        var nuevo = antiguo with { HechoId = Guid.NewGuid(), Desde = martes };
        MotorAvisosInbound.Evaluar(martes, Grupo, [carga, resumen], [antiguo, nuevo], SinAvisos, Lunes.AddDays(-1))
            .Should().ContainSingle().Which.Clave.Should().Be(new ClaveAvisoInbound(Grupo, carga.Id, nuevo.HechoId, martes));
    }

    [Fact]
    public void Al_reanudar_se_omite_la_ocurrencia_en_pausa_y_se_recupera_la_siguiente_del_mismo_hecho()
    {
        var regla = Propia(PautaAvisoInbound.PorEstado(3, EstadoParaAvisoInbound.PendienteDeSubir));
        var pausada = regla.CambiarEstado(false, Lunes.AddDays(-1));
        var reanudada = pausada.CambiarEstado(true, Lunes.AddDays(1));
        var hecho = new HechoParaAvisoInbound(Guid.NewGuid(), EstadoParaAvisoInbound.PendienteDeSubir, Lunes, false);
        MotorAvisosInbound.Evaluar(Lunes.AddDays(2), Grupo, [reanudada], [hecho], SinAvisos).Should().BeEmpty();
        MotorAvisosInbound.Evaluar(Lunes.AddDays(4), Grupo, [reanudada], [hecho], SinAvisos)
            .Should().ContainSingle().Which.Clave.DiaPrevisto.Should().Be(Lunes.AddDays(3));
    }

    [Fact]
    public void Cambiar_el_umbral_no_recupera_fechas_anteriores_al_cambio()
    {
        var regla = Propia(PautaAvisoInbound.Vencimiento(7));
        var editada = regla.Editar(regla.Nombre, PautaAvisoInbound.Vencimiento(10), Lunes);
        var posterior = VenceEn(11);
        MotorAvisosInbound.Evaluar(Lunes.AddDays(2), Grupo, [editada], [VenceEn(9), posterior], SinAvisos)
            .Should().ContainSingle().Which.Clave.Should()
            .Be(new ClaveAvisoInbound(Grupo, regla.Id, posterior.HechoId, Lunes.AddDays(1)));
    }

    [Fact]
    public void La_ola_de_siete_dias_no_corta_la_anterior_si_el_Centro_se_anadio_despues_del_dia_previsto()
    {
        var centro = Guid.NewGuid();
        var siete = ReglaAvisoTenantInbound.DeSerieIniciales(Alta).Single(r => r.DiasUmbral == 7);
        siete.EditarCentrosVisibles(false, [centro], new HashSet<Guid> { centro }, Lunes.AddDays(1), visibilidadCompleta: true);
        var quince = ReglaAvisoInbound.VencimientoDeSerie(Guid.NewGuid(), 15, Alta);
        var repetida = quince.Editar(quince.Nombre, PautaAvisoInbound.Vencimiento(15, 2), Alta);
        var hecho = VenceEn(7) with { CentroId = centro };
        var hoy = Lunes.AddDays(2);
        MotorAvisosInbound.Evaluar(hoy, Grupo, [repetida, siete.ParaMotor()], [hecho], SinAvisos)
            .Should().ContainSingle().Which.Clave.Should().Be(new ClaveAvisoInbound(Grupo, quince.Id, hecho.HechoId, hoy));
    }

    [Fact]
    public void La_siguiente_ola_de_serie_corta_la_repeticion_solo_si_esta_activa()
    {
        var quince = ReglaAvisoInbound.VencimientoDeSerie(Guid.NewGuid(), 15, Alta);
        var repetida = quince.Editar(quince.Nombre, PautaAvisoInbound.Vencimiento(15, 2), Alta);
        var siete = ReglaAvisoInbound.VencimientoDeSerie(Guid.NewGuid(), 7, Alta);
        var pausada = siete.CambiarEstado(false, Lunes);
        var hecho = VenceEn(7);
        MotorAvisosInbound.Evaluar(Lunes, Grupo, [repetida, siete], [hecho], SinAvisos)
            .Should().ContainSingle().Which.Clave.ReglaId.Should().Be(siete.Id);
        MotorAvisosInbound.Evaluar(Lunes, Grupo, [repetida, pausada], [hecho], SinAvisos)
            .Should().ContainSingle().Which.Clave.Should().Be(new ClaveAvisoInbound(Grupo, quince.Id, hecho.HechoId, Lunes));

        var aTresDias = Lunes.AddDays(4);
        var reanudada = pausada.CambiarEstado(true, aTresDias);
        MotorAvisosInbound.Evaluar(aTresDias, Grupo, [repetida, reanudada], [hecho], SinAvisos)
            .Should().ContainSingle().Which.Clave.Should()
            .Be(new ClaveAvisoInbound(Grupo, quince.Id, hecho.HechoId, aTresDias));
    }

    [Fact]
    public void La_ola_recuperada_no_se_duplica_ni_oculta_una_regla_propia()
    {
        var quince = ReglaAvisoInbound.VencimientoDeSerie(Guid.NewGuid(), 15, Alta);
        var siete = ReglaAvisoInbound.VencimientoDeSerie(Guid.NewGuid(), 7, Alta);
        var diez = Propia(PautaAvisoInbound.Vencimiento(10));
        ReglaAvisoInbound[] reglas = [quince, siete, diez];
        var hecho = VenceEn(10);
        var avisos = MotorAvisosInbound.Evaluar(Lunes, Grupo, reglas, [hecho], SinAvisos);
        avisos.Select(a => a.Clave.ReglaId).Should().BeEquivalentTo(new[] { quince.Id, diez.Id });

        var claves = avisos.Select(a => a.Clave).ToHashSet();
        MotorAvisosInbound.Evaluar(Lunes.AddDays(4), Grupo, reglas, [hecho], claves)
            .Should().ContainSingle().Which.Clave.Should()
            .Be(new ClaveAvisoInbound(Grupo, siete.Id, hecho.HechoId, Lunes.AddDays(3)));
    }

    [Fact]
    public void Repetir_conserva_el_calendario_del_umbral_y_el_dia_que_vence_solo_avisa_el_umbral_cero()
    {
        var regla = Propia(PautaAvisoInbound.Vencimiento(10, 3));
        var hecho = VenceEn(10);
        var aviso = MotorAvisosInbound.Evaluar(Lunes.AddDays(7), Grupo, [regla], [hecho], SinAvisos).Single();
        aviso.Clave.DiaPrevisto.Should().Be(Lunes.AddDays(6));
        HashSet<ClaveAvisoInbound> programados = [aviso.Clave];
        MotorAvisosInbound.Evaluar(Lunes.AddDays(8), Grupo, [regla], [hecho], programados).Should().BeEmpty();
        MotorAvisosInbound.Evaluar(Lunes.AddDays(9), Grupo, [regla], [hecho], programados)
            .Should().ContainSingle().Which.Clave.DiaPrevisto.Should().Be(Lunes.AddDays(9));

        var mismoDia = Propia(PautaAvisoInbound.Vencimiento(0));
        MotorAvisosInbound.Evaluar(Lunes.AddDays(10), Grupo, [regla, mismoDia], [hecho], SinAvisos)
            .Should().ContainSingle().Which.Clave.ReglaId.Should().Be(mismoDia.Id);
    }

    [Theory]
    [InlineData(EstadoVeredictoInbound.EnVentana)]
    [InlineData(EstadoVeredictoInbound.Deshecho)]
    [InlineData(EstadoVeredictoInbound.Descartado)]
    [InlineData(null)]
    public void Solo_el_rechazo_materializado_avisa_y_entra_en_el_resumen(EstadoVeredictoInbound? estado)
    {
        var rechazo = ReglaAvisoInbound.RechazoDeSerie(Guid.NewGuid(), Alta);
        var resumen = ReglaAvisoInbound.ResumenDeSerie(Guid.NewGuid(), Alta);
        var hecho = new HechoParaAvisoInbound(Guid.NewGuid(), EstadoParaAvisoInbound.Rechazado, Lunes, false, Veredicto: estado);
        MotorAvisosInbound.Evaluar(Lunes, Grupo, [rechazo, resumen], [hecho], SinAvisos).Should().BeEmpty();

        var materializado = hecho with { Veredicto = EstadoVeredictoInbound.Materializado };
        var avisos = MotorAvisosInbound.Evaluar(Lunes, Grupo, [rechazo, resumen], [materializado], SinAvisos);
        avisos.Select(a => a.Clave.ReglaId).Should().BeEquivalentTo(new[] { rechazo.Id, resumen.Id });
        var claves = avisos.Select(a => a.Clave).ToHashSet();
        MotorAvisosInbound.Evaluar(Lunes.AddDays(1), Grupo, [rechazo], [materializado], claves).Should().BeEmpty();
        var nuevo = materializado with { HechoId = Guid.NewGuid(), Estado = EstadoParaAvisoInbound.Incompleto };
        MotorAvisosInbound.Evaluar(Lunes, Grupo, [rechazo], [nuevo], claves).Should().ContainSingle();
    }

    [Fact]
    public void La_tolerancia_empieza_despues_de_vencer_y_se_repite_hasta_el_ultimo_dia_incluido()
    {
        var regla = Propia(PautaAvisoInbound.PorEstado(2, EstadoParaAvisoInbound.EnTolerancia));
        var fin = Lunes.AddDays(3);
        var hecho = new HechoParaAvisoInbound(Guid.NewGuid(), EstadoParaAvisoInbound.EnTolerancia, Lunes.AddDays(1), false, Lunes, fin);
        MotorAvisosInbound.Evaluar(Lunes, Grupo, [regla], [hecho with { Desde = Lunes }], SinAvisos).Should().BeEmpty();
        var primero = MotorAvisosInbound.Evaluar(Lunes.AddDays(1), Grupo, [regla], [hecho], SinAvisos).Single();
        primero.ToleranciaHasta.Should().Be(fin);
        HashSet<ClaveAvisoInbound> claves = [primero.Clave];
        MotorAvisosInbound.Evaluar(Lunes.AddDays(2), Grupo, [regla], [hecho], claves).Should().BeEmpty();
        MotorAvisosInbound.Evaluar(fin, Grupo, [regla], [hecho], claves)
            .Should().ContainSingle().Which.Clave.DiaPrevisto.Should().Be(fin);
        MotorAvisosInbound.Evaluar(fin.AddDays(1), Grupo, [regla], [hecho], claves).Should().BeEmpty();
    }

    [Fact]
    public void Cada_documento_pendiente_de_validar_avisa_una_vez_y_el_resumen_se_recupera_agrupado()
    {
        var carga = Propia(PautaAvisoInbound.DocumentoNuevo());
        var resumen = ReglaAvisoInbound.ResumenDeSerie(Guid.NewGuid(), Alta);
        var uno = new HechoParaAvisoInbound(Guid.NewGuid(), EstadoParaAvisoInbound.PendienteDeValidar, Lunes, false);
        var otro = uno with { HechoId = Guid.NewGuid() };
        var ayer = Lunes.AddDays(-1);
        var avisos = MotorAvisosInbound.Evaluar(Lunes.AddDays(1), Grupo, [carga, resumen], [uno, otro, VenceEn(7)], SinAvisos, ayer);
        avisos.Select(a => a.Clave).Should().BeEquivalentTo(new[]
        {
            new ClaveAvisoInbound(Grupo, carga.Id, uno.HechoId, Lunes),
            new ClaveAvisoInbound(Grupo, carga.Id, otro.HechoId, Lunes),
            new ClaveAvisoInbound(Grupo, resumen.Id, null, Lunes),
        });
        var claves = avisos.Select(a => a.Clave).ToHashSet();
        MotorAvisosInbound.Evaluar(Lunes.AddDays(1), Grupo, [carga, resumen], [uno, otro], claves, ayer).Should().BeEmpty();
        MotorAvisosInbound.Evaluar(Lunes.AddDays(1), Grupo, [resumen], [uno], SinAvisos, Lunes).Should().BeEmpty();
        MotorAvisosInbound.Evaluar(Lunes.AddDays(7), Grupo, [carga, resumen], [uno, otro], claves)
            .Should().ContainSingle().Which.Clave.DiaPrevisto.Should().Be(Lunes.AddDays(7));
    }

    [Theory]
    [InlineData(3, 28, 23, 23)]
    [InlineData(10, 24, 22, 25)]
    public void La_repeticion_diaria_cambia_en_la_medianoche_de_Madrid_incluso_al_cambiar_la_hora(
        int mes, int dia, int horaUtc, int horasDelDia)
    {
        var inicio = new DateTimeOffset(2026, mes, dia, horaUtc, 0, 0, TimeSpan.Zero);
        var siguiente = inicio.AddHours(horasDelDia);
        var desde = DiaDeNegocio.De(inicio);
        var regla = Propia(PautaAvisoInbound.PorEstado(1, EstadoParaAvisoInbound.PendienteDeSubir));
        var hecho = new HechoParaAvisoInbound(Guid.NewGuid(), EstadoParaAvisoInbound.PendienteDeSubir, desde, false);
        HashSet<ClaveAvisoInbound> claves = [new(Grupo, regla.Id, hecho.HechoId, desde)];
        MotorAvisosInbound.Evaluar(DiaDeNegocio.De(siguiente.AddSeconds(-1)), Grupo, [regla], [hecho], claves).Should().BeEmpty();
        MotorAvisosInbound.Evaluar(DiaDeNegocio.De(siguiente), Grupo, [regla], [hecho], claves)
            .Should().ContainSingle().Which.Clave.DiaPrevisto.Should().Be(desde.AddDays(1));
    }

    [Fact]
    public void Los_tipos_que_revelan_salud_no_generan_avisos_ni_siquiera_un_resumen()
    {
        ReglaAvisoInbound[] reglas =
        [
            Propia(PautaAvisoInbound.Vencimiento(10)),
            ReglaAvisoInbound.RechazoDeSerie(Guid.NewGuid(), Alta),
            Propia(PautaAvisoInbound.DocumentoNuevo()),
            ReglaAvisoInbound.ResumenDeSerie(Guid.NewGuid(), Alta),
        ];
        HechoParaAvisoInbound[] hechos =
        [
            VenceEn(10),
            new(Guid.NewGuid(), EstadoParaAvisoInbound.Rechazado, Lunes, false, Veredicto: EstadoVeredictoInbound.Materializado),
            new(Guid.NewGuid(), EstadoParaAvisoInbound.PendienteDeValidar, Lunes, false),
        ];
        MotorAvisosInbound.Evaluar(Lunes, Grupo, reglas, hechos, SinAvisos).Should().HaveCount(4);
        var sensibles = hechos.Select(h => h with { RevelaSalud = true });
        MotorAvisosInbound.Evaluar(Lunes, Grupo, reglas, sensibles, SinAvisos).Should().BeEmpty();
    }
}
