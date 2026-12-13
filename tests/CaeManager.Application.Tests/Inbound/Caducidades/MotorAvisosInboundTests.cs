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
    private static readonly HashSet<ClaveAvisoInbound> SinAvisos = [];

    private static HechoParaAvisoInbound VenceEn(int dias) =>
        new(Guid.NewGuid(), EstadoParaAvisoInbound.Vigente, Lunes.AddDays(-60), false, Lunes.AddDays(dias));

    private static ReglaAvisoInbound Propia(PautaAvisoInbound pauta) =>
        ReglaAvisoInbound.Propia(Guid.NewGuid(), "Aviso propio", pauta);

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
        var reglas = OlasAvisoVencimientoInbound.Dias.Select(d => ReglaAvisoInbound.VencimientoDeSerie(Guid.NewGuid(), d)).ToArray();
        var hecho = VenceEn(dias);
        var avisos = MotorAvisosInbound.Evaluar(Lunes, reglas, [hecho], SinAvisos);

        if (umbral is not { } ola)
        {
            avisos.Should().BeEmpty();
            return;
        }

        var regla = reglas.Single(r => r.Pauta.DiasUmbral == ola);
        avisos.Should().ContainSingle().Which.Clave.Should().Be(new ClaveAvisoInbound(regla.Id, hecho.HechoId, Lunes.AddDays(dias - ola)));
    }

    [Fact]
    public void El_umbral_propio_de_diez_dias_se_recupera_una_vez_aunque_se_repita_la_pasada()
    {
        var regla = Propia(PautaAvisoInbound.Vencimiento(10));
        var hecho = VenceEn(10);
        MotorAvisosInbound.Evaluar(Lunes.AddDays(-1), [regla], [hecho], SinAvisos).Should().BeEmpty();
        var puntual = MotorAvisosInbound.Evaluar(Lunes, [regla], [hecho], SinAvisos).Single();
        puntual.Clave.DiaPrevisto.Should().Be(Lunes);
        var tarde = MotorAvisosInbound.Evaluar(Lunes.AddDays(2), [regla], [hecho, hecho], SinAvisos);
        tarde.Should().Equal(puntual);
        var programados = tarde.Select(a => a.Clave).ToHashSet();
        MotorAvisosInbound.Evaluar(Lunes.AddDays(3), [regla], [hecho], programados).Should().BeEmpty();
        MotorAvisosInbound.Evaluar(Lunes, [regla.CambiarEstado(false)], [hecho], SinAvisos).Should().BeEmpty();
    }

    [Fact]
    public void La_ola_recuperada_no_se_duplica_ni_oculta_una_regla_propia()
    {
        var quince = ReglaAvisoInbound.VencimientoDeSerie(Guid.NewGuid(), 15);
        var siete = ReglaAvisoInbound.VencimientoDeSerie(Guid.NewGuid(), 7);
        var diez = Propia(PautaAvisoInbound.Vencimiento(10));
        ReglaAvisoInbound[] reglas = [quince, siete, diez];
        var hecho = VenceEn(10);
        var avisos = MotorAvisosInbound.Evaluar(Lunes, reglas, [hecho], SinAvisos);
        avisos.Select(a => a.Clave.ReglaId).Should().BeEquivalentTo(new[] { quince.Id, diez.Id });

        var claves = avisos.Select(a => a.Clave).ToHashSet();
        MotorAvisosInbound.Evaluar(Lunes.AddDays(4), reglas, [hecho], claves)
            .Should().ContainSingle().Which.Clave.Should().Be(new ClaveAvisoInbound(siete.Id, hecho.HechoId, Lunes.AddDays(3)));
    }

    [Fact]
    public void Repetir_conserva_el_calendario_del_umbral_y_el_dia_que_vence_solo_avisa_el_umbral_cero()
    {
        var regla = Propia(PautaAvisoInbound.Vencimiento(10, 3));
        var hecho = VenceEn(10);
        var aviso = MotorAvisosInbound.Evaluar(Lunes.AddDays(7), [regla], [hecho], SinAvisos).Single();
        aviso.Clave.DiaPrevisto.Should().Be(Lunes.AddDays(6));
        HashSet<ClaveAvisoInbound> programados = [aviso.Clave];
        MotorAvisosInbound.Evaluar(Lunes.AddDays(8), [regla], [hecho], programados).Should().BeEmpty();
        MotorAvisosInbound.Evaluar(Lunes.AddDays(9), [regla], [hecho], programados)
            .Should().ContainSingle().Which.Clave.DiaPrevisto.Should().Be(Lunes.AddDays(9));

        var mismoDia = Propia(PautaAvisoInbound.Vencimiento(0));
        MotorAvisosInbound.Evaluar(Lunes.AddDays(10), [regla, mismoDia], [hecho], SinAvisos)
            .Should().ContainSingle().Which.Clave.ReglaId.Should().Be(mismoDia.Id);
    }

    [Theory]
    [InlineData(EstadoVeredictoInbound.EnVentana)]
    [InlineData(EstadoVeredictoInbound.Deshecho)]
    [InlineData(EstadoVeredictoInbound.Descartado)]
    [InlineData(null)]
    public void Solo_el_rechazo_materializado_avisa_y_entra_en_el_resumen(EstadoVeredictoInbound? estado)
    {
        var rechazo = ReglaAvisoInbound.RechazoDeSerie(Guid.NewGuid());
        var resumen = ReglaAvisoInbound.ResumenDeSerie(Guid.NewGuid());
        var hecho = new HechoParaAvisoInbound(Guid.NewGuid(), EstadoParaAvisoInbound.Rechazado, Lunes, false, Veredicto: estado);
        MotorAvisosInbound.Evaluar(Lunes, [rechazo, resumen], [hecho], SinAvisos).Should().BeEmpty();

        var materializado = hecho with { Veredicto = EstadoVeredictoInbound.Materializado };
        var avisos = MotorAvisosInbound.Evaluar(Lunes, [rechazo, resumen], [materializado], SinAvisos);
        avisos.Select(a => a.Clave.ReglaId).Should().BeEquivalentTo(new[] { rechazo.Id, resumen.Id });
        var claves = avisos.Select(a => a.Clave).ToHashSet();
        MotorAvisosInbound.Evaluar(Lunes.AddDays(1), [rechazo], [materializado], claves).Should().BeEmpty();
        var nuevo = materializado with { HechoId = Guid.NewGuid(), Estado = EstadoParaAvisoInbound.Incompleto };
        MotorAvisosInbound.Evaluar(Lunes, [rechazo], [nuevo], claves).Should().ContainSingle();
    }

    [Fact]
    public void La_tolerancia_empieza_despues_de_vencer_y_se_repite_hasta_el_ultimo_dia_incluido()
    {
        var regla = Propia(PautaAvisoInbound.PorEstado(2, EstadoParaAvisoInbound.EnTolerancia));
        var fin = Lunes.AddDays(3);
        var hecho = new HechoParaAvisoInbound(Guid.NewGuid(), EstadoParaAvisoInbound.EnTolerancia, Lunes.AddDays(1), false, Lunes, fin);
        MotorAvisosInbound.Evaluar(Lunes, [regla], [hecho with { Desde = Lunes }], SinAvisos).Should().BeEmpty();
        var primero = MotorAvisosInbound.Evaluar(Lunes.AddDays(1), [regla], [hecho], SinAvisos).Single();
        primero.ToleranciaHasta.Should().Be(fin);
        HashSet<ClaveAvisoInbound> claves = [primero.Clave];
        MotorAvisosInbound.Evaluar(Lunes.AddDays(2), [regla], [hecho], claves).Should().BeEmpty();
        MotorAvisosInbound.Evaluar(fin, [regla], [hecho], claves).Should().ContainSingle().Which.Clave.DiaPrevisto.Should().Be(fin);
        MotorAvisosInbound.Evaluar(fin.AddDays(1), [regla], [hecho], claves).Should().BeEmpty();
    }

    [Fact]
    public void Cada_documento_pendiente_de_validar_avisa_una_vez_y_el_resumen_se_recupera_agrupado()
    {
        var carga = Propia(PautaAvisoInbound.DocumentoNuevo());
        var resumen = ReglaAvisoInbound.ResumenDeSerie(Guid.NewGuid());
        var uno = new HechoParaAvisoInbound(Guid.NewGuid(), EstadoParaAvisoInbound.PendienteDeValidar, Lunes, false);
        var otro = uno with { HechoId = Guid.NewGuid() };
        var ayer = Lunes.AddDays(-1);
        var avisos = MotorAvisosInbound.Evaluar(Lunes.AddDays(1), [carga, resumen], [uno, otro, VenceEn(7)], SinAvisos, ayer);
        avisos.Select(a => a.Clave).Should().BeEquivalentTo(new[]
        {
            new ClaveAvisoInbound(carga.Id, uno.HechoId, Lunes),
            new ClaveAvisoInbound(carga.Id, otro.HechoId, Lunes),
            new ClaveAvisoInbound(resumen.Id, null, Lunes),
        });
        var claves = avisos.Select(a => a.Clave).ToHashSet();
        MotorAvisosInbound.Evaluar(Lunes.AddDays(1), [carga, resumen], [uno, otro], claves, ayer).Should().BeEmpty();
        MotorAvisosInbound.Evaluar(Lunes.AddDays(1), [resumen], [uno], SinAvisos, Lunes).Should().BeEmpty();
        MotorAvisosInbound.Evaluar(Lunes.AddDays(7), [carga, resumen], [uno, otro], claves)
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
        HashSet<ClaveAvisoInbound> claves = [new(regla.Id, hecho.HechoId, desde)];
        MotorAvisosInbound.Evaluar(DiaDeNegocio.De(siguiente.AddSeconds(-1)), [regla], [hecho], claves).Should().BeEmpty();
        MotorAvisosInbound.Evaluar(DiaDeNegocio.De(siguiente), [regla], [hecho], claves)
            .Should().ContainSingle().Which.Clave.DiaPrevisto.Should().Be(desde.AddDays(1));
    }

    [Fact]
    public void Los_tipos_que_revelan_salud_no_generan_avisos_ni_siquiera_un_resumen()
    {
        ReglaAvisoInbound[] reglas =
        [
            Propia(PautaAvisoInbound.Vencimiento(10)),
            ReglaAvisoInbound.RechazoDeSerie(Guid.NewGuid()),
            Propia(PautaAvisoInbound.DocumentoNuevo()),
            ReglaAvisoInbound.ResumenDeSerie(Guid.NewGuid()),
        ];
        HechoParaAvisoInbound[] hechos =
        [
            VenceEn(10),
            new(Guid.NewGuid(), EstadoParaAvisoInbound.Rechazado, Lunes, false, Veredicto: EstadoVeredictoInbound.Materializado),
            new(Guid.NewGuid(), EstadoParaAvisoInbound.PendienteDeValidar, Lunes, false),
        ];
        MotorAvisosInbound.Evaluar(Lunes, reglas, hechos, SinAvisos).Should().HaveCount(4);
        var sensibles = hechos.Select(h => h with { RevelaSalud = true });
        MotorAvisosInbound.Evaluar(Lunes, reglas, sensibles, SinAvisos).Should().BeEmpty();
    }
}
