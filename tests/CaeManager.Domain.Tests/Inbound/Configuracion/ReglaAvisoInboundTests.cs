using CaeManager.Domain.Inbound.Configuracion;
using FluentAssertions;

namespace CaeManager.Domain.Tests.Inbound.Configuracion;

public class ReglaAvisoInboundTests
{
    [Fact]
    public void La_regla_de_serie_admite_ajustes_y_pausa_pero_conserva_nombre_disparador_y_origen()
    {
        var regla = ReglaAvisoInbound.VencimientoDeSerie(Guid.NewGuid(), 15);
        var ajustada = regla.CambiarEstado(false).Editar(regla.Nombre, PautaAvisoInbound.Vencimiento(10, 2));

        ajustada.Id.Should().Be(regla.Id);
        ajustada.DeSerie.Should().BeTrue();
        ajustada.Activa.Should().BeFalse();
        ajustada.Pauta.DiasUmbral.Should().Be(10);
        ajustada.Pauta.RepetirCadaDias.Should().Be(2);
        ajustada.CambiarEstado(true).Activa.Should().BeTrue();
        ajustada.Invoking(r => r.Editar("Otro nombre", r.Pauta)).Should().Throw<InvalidOperationException>();
        ajustada.Invoking(r => r.Editar(r.Nombre, PautaAvisoInbound.DocumentoNuevo())).Should().Throw<InvalidOperationException>();
        ajustada.Invoking(r => r.ExigirEliminable()).Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void La_regla_propia_admite_cambiar_nombre_y_disparador_y_se_puede_eliminar()
    {
        var regla = ReglaAvisoInbound.Propia(Guid.NewGuid(), "Carga", PautaAvisoInbound.DocumentoNuevo());
        var editada = regla.Editar("Viernes", PautaAvisoInbound.ResumenSemanal(DayOfWeek.Friday));

        editada.Nombre.Should().Be("Viernes");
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
