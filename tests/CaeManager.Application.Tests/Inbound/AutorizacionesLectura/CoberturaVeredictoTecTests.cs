using CaeManager.Application.Inbound.AutorizacionesLectura;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.AutorizacionesLectura;

public class CoberturaVeredictoTecTests
{
    [Fact]
    public void La_cobertura_pertenece_al_original_del_contrato_y_al_nivel_visible()
    {
        var contrato = Guid.NewGuid();
        var original = Guid.NewGuid();
        var nivel = Guid.NewGuid();
        var fila = new VeredictoConEnlaceTec(new(contrato, original, Guid.NewGuid(), EstadoVeredictoTec.Aceptada,
            null, null, DateTime.UnixEpoch, null, null, false), null);
        fila.CubrePorEquivalencia(contrato, original, nivel).Should().BeFalse();

        var cubierta = fila with { RequisitosPorEquivalencia = [nivel] };
        cubierta.CubrePorEquivalencia(contrato, original, nivel).Should().BeTrue();
        cubierta.CubrePorEquivalencia(Guid.NewGuid(), original, nivel).Should().BeFalse();
        cubierta.CubrePorEquivalencia(contrato, Guid.NewGuid(), nivel).Should().BeFalse();
        cubierta.CubrePorEquivalencia(contrato, original, Guid.NewGuid()).Should().BeFalse();
        (cubierta with { EquivalenciaReservada = true }).CubrePorEquivalencia(contrato, original, nivel).Should().BeFalse();
    }
}
