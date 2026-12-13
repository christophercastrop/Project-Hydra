using CaeManager.Domain.Inbound.Configuracion;
using FluentAssertions;

namespace CaeManager.Domain.Tests.Inbound.Configuracion;

public class ReglaAvisoInboundTests
{
    private static readonly DateOnly Alta = new(2026, 3, 23);
    private static readonly DateOnly Hoy = Alta.AddDays(1);

    [Fact]
    public void La_regla_de_serie_admite_ajustes_y_pausa_pero_conserva_nombre_disparador_y_origen()
    {
        var regla = ReglaAvisoInbound.VencimientoDeSerie(Guid.NewGuid(), 15, Alta);
        var ajustada = regla.CambiarEstado(false, Alta).Editar($" {regla.Nombre} ", PautaAvisoInbound.Vencimiento(10, 2), Hoy);

        ajustada.Id.Should().Be(regla.Id);
        ajustada.Nombre.Should().Be(regla.Nombre);
        ajustada.ActivaDesde.Should().Be(Hoy);
        ajustada.DeSerie.Should().BeTrue();
        ajustada.Activa.Should().BeFalse();
        ajustada.Pauta.DiasUmbral.Should().Be(10);
        ajustada.Pauta.RepetirCadaDias.Should().Be(2);
        ajustada.CambiarEstado(true, Hoy).Activa.Should().BeTrue();
        ajustada.Invoking(r => r.Editar("Otro nombre", r.Pauta, Hoy)).Should().Throw<InvalidOperationException>();
        ajustada.Invoking(r => r.Editar(r.Nombre, PautaAvisoInbound.DocumentoNuevo(), Hoy))
            .Should().Throw<InvalidOperationException>();
        ajustada.Invoking(r => r.ExigirEliminable()).Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void La_regla_propia_admite_cambiar_nombre_y_disparador_y_se_puede_eliminar()
    {
        var regla = ReglaAvisoInbound.Propia(Guid.NewGuid(), "Carga", PautaAvisoInbound.DocumentoNuevo(), Alta);
        regla.Editar(regla.Nombre, PautaAvisoInbound.Vencimiento(0), Hoy).ActivaDesde.Should().Be(Hoy);
        var editada = regla.Editar("Viernes", PautaAvisoInbound.ResumenSemanal(DayOfWeek.Friday), Hoy);

        editada.Nombre.Should().Be("Viernes");
        editada.ActivaDesde.Should().Be(Hoy);
        editada.Pauta.Disparador.Should().Be(DisparadorAvisoInbound.ResumenPeriodico);
        editada.Pauta.DiaResumen.Should().Be(DayOfWeek.Friday);
        editada.Invoking(r => r.ExigirEliminable()).Should().NotThrow();
    }

    [Theory]
    [InlineData(-1, 0)]
    [InlineData(91, 0)]
    [InlineData(10, -1)]
    [InlineData(10, 31)]
    public void El_umbral_va_de_cero_a_noventa_y_la_repeticion_hasta_treinta(int dias, int repeticion)
    {
        var crear = () => PautaAvisoInbound.Vencimiento(dias, repeticion);
        crear.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void Solo_reanudar_o_cambiar_la_pauta_reinicia_la_fecha_de_activacion()
    {
        var pauta = PautaAvisoInbound.PorEstado(2, EstadoParaAvisoInbound.Incompleto, EstadoParaAvisoInbound.Rechazado);
        var regla = ReglaAvisoInbound.Propia(Guid.NewGuid(), "Estados", pauta, Alta);
        var equivalente = PautaAvisoInbound.PorEstado(2, EstadoParaAvisoInbound.Rechazado, EstadoParaAvisoInbound.Incompleto);
        regla.Editar("Otro nombre", equivalente, Hoy).ActivaDesde.Should().Be(Alta);
        regla.CambiarEstado(true, Hoy).ActivaDesde.Should().Be(Alta);
        var pausada = regla.CambiarEstado(false, Hoy);
        pausada.ActivaDesde.Should().Be(Alta);
        pausada.CambiarEstado(true, Hoy.AddDays(1)).ActivaDesde.Should().Be(Hoy.AddDays(1));

        var unEstado = PautaAvisoInbound.PorEstado(2, EstadoParaAvisoInbound.Rechazado);
        regla.Editar(regla.Nombre, unEstado, Hoy).ActivaDesde.Should().Be(Hoy);
        var serie = ReglaAvisoInbound.VencimientoDeSerie(Guid.NewGuid(), 7, Alta);
        serie.Editar(serie.Nombre, PautaAvisoInbound.Vencimiento(7, 2), Hoy).ActivaDesde.Should().Be(Hoy);
        var resumen = ReglaAvisoInbound.ResumenDeSerie(Guid.NewGuid(), Alta);
        resumen.Editar(resumen.Nombre, PautaAvisoInbound.ResumenSemanal(DayOfWeek.Friday), Hoy).ActivaDesde.Should().Be(Hoy);
    }

    [Fact]
    public void La_edicion_y_la_pauta_por_estado_rechazan_argumentos_nulos()
    {
        var regla = ReglaAvisoInbound.ResumenDeSerie(Guid.NewGuid(), Alta);
        regla.Invoking(r => r.Editar(r.Nombre, null!, Hoy)).Should().Throw<ArgumentNullException>().WithParameterName("pauta");
        var sinEstados = () => PautaAvisoInbound.PorEstado(1, null!);
        sinEstados.Should().Throw<ArgumentNullException>().WithParameterName("estados");
    }

    [Fact]
    public void Por_estado_exige_estados_elegibles_y_conserva_la_seleccion()
    {
        var vacia = () => PautaAvisoInbound.PorEstado(1);
        var noElegible = () => PautaAvisoInbound.PorEstado(1, EstadoParaAvisoInbound.PendienteDeValidar);
        var sinIntervalo = () => PautaAvisoInbound.PorEstado(0, EstadoParaAvisoInbound.PendienteDeSubir);
        vacia.Should().Throw<ArgumentException>();
        noElegible.Should().Throw<ArgumentException>();
        sinIntervalo.Should().Throw<ArgumentOutOfRangeException>();

        var estados = new[] { EstadoParaAvisoInbound.EnTolerancia };
        var pauta = PautaAvisoInbound.PorEstado(3, estados);
        estados[0] = EstadoParaAvisoInbound.Rechazado;
        pauta.Estados.Should().Equal(EstadoParaAvisoInbound.EnTolerancia);
    }
}
