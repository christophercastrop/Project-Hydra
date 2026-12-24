using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.Requisitos;
using FluentAssertions;

namespace CaeManager.Application.Tests.Documentos;

/// <summary>
/// Sumar meses a un fin de mes da el mismo día en las tres reglas que lo hacen: la vigencia de un Documento, la periodicidad
/// propia de un Centro y la vigencia fija de un requisito Inbound. Si el mes de destino no tiene ese día, vence el último.
/// </summary>
public class VencimientoAFinDeMesEntreReglasTests
{
    [Theory]
    [InlineData("2026-01-31", 1, "2026-02-28")]
    [InlineData("2028-01-31", 1, "2028-02-29")]
    [InlineData("2026-01-31", 3, "2026-04-30")]
    [InlineData("2026-08-31", 6, "2027-02-28")]
    [InlineData("2027-08-31", 6, "2028-02-29")]
    [InlineData("2028-02-29", 12, "2029-02-28")]
    [InlineData("2028-02-29", 48, "2032-02-29")]
    [InlineData("2026-02-28", 1, "2026-03-28")]
    [InlineData("2026-12-31", 2, "2027-02-28")]
    public void Vence_el_mismo_dia_en_las_tres_reglas(string emitido, int meses, string vence)
    {
        var emision = DateOnly.ParseExact(emitido, "yyyy-MM-dd");
        var vencimiento = DateOnly.ParseExact(vence, "yyyy-MM-dd");

        CalculadoraEstadoDocumento.CalcularFechaVencimiento(emision, meses).Should().Be(vencimiento);

        // Con una fecha propia muy posterior: manda la periodicidad del Centro.
        ReglaBloqueoDeAcceso.VencimientoEfectivo(
                new DocumentoParaAcceso(VigenciaDocumento.VenceEl(emision.AddYears(20)), emision), meses)
            .Should().Be(vencimiento);

        var vigencia = new VigenciaNivel(ModoVigenciaRequisito.Fija, meses);
        ValoradorRequisitoInbound.ValorarVigencias([vigencia], 0, emision, null, vencimiento)
            .Should().Be(new ResultadoRequisito(EstadoAptitudInbound.Apto, null, vencimiento), "el último día todavía vale");
        ValoradorRequisitoInbound.ValorarVigencias([vigencia], 0, emision, null, vencimiento.AddDays(1))
            .Estado.Should().Be(EstadoAptitudInbound.NoApto, "al día siguiente ya no");
    }
}
