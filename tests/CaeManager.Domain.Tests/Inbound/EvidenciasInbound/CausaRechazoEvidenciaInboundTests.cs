using CaeManager.Domain.Inbound.EvidenciasInbound;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Inbound.EvidenciasInbound;

public class CausaRechazoEvidenciaInboundTests
{
    private static IEnumerable<(string Nombre, int Ordinal)> Valores<T>() where T : struct, Enum =>
        Enum.GetValues<T>().Select(v => (v.ToString(), Convert.ToInt32(v, System.Globalization.CultureInfo.InvariantCulture)));

    [Fact]
    public void Los_estados_conservan_sus_nombres_y_ordinales_historicos()
    {
        Valores<EstadoEvidenciaInbound>().Should().Equal(("Aceptada", 2), ("Rechazada", 3));
    }

    [Fact]
    public void Las_causas_conservan_sus_nombres_y_ordinales_y_anaden_Incompleto()
    {
        Valores<CausaRechazoEvidenciaInbound>().Should().Equal(
            ("Ilegible", 0), ("DocumentoEquivocado", 1), ("DatosErroneos", 2), ("CaducadoAlPresentar", 3),
            ("FaltaFirmaOSello", 4), ("FormatoNoAdmitido", 5), ("Otro", 6), ("Incompleto", 7));
    }

    [Theory]
    [InlineData(CausaRechazoEvidenciaInbound.Ilegible)]
    [InlineData(CausaRechazoEvidenciaInbound.CaducadoAlPresentar)]
    [InlineData(CausaRechazoEvidenciaInbound.Otro)]
    public void Rechazar_guarda_la_causa_propia_de_Inbound(CausaRechazoEvidenciaInbound causa)
    {
        var evidencia = Aceptada();

        evidencia.Rechazar(causa, "No se lee.", Guid.NewGuid(), DateTime.UtcNow);

        evidencia.Estado.Should().Be(EstadoEvidenciaInbound.Rechazada);
        evidencia.CausaRechazo.Should().Be(causa);
    }

    [Theory]
    [InlineData((CausaRechazoEvidenciaInbound)99)]
    [InlineData(CausaRechazoEvidenciaInbound.Incompleto)]
    public void Ni_una_causa_desconocida_ni_Incompleto_se_escriben_en_la_evidencia(CausaRechazoEvidenciaInbound causa)
    {
        var evidencia = Aceptada();

        var accion = () => evidencia.Rechazar(causa, "No se lee.", Guid.NewGuid(), DateTime.UtcNow);

        accion.Should().Throw<ArgumentException>().WithParameterName("causa");
        evidencia.Estado.Should().Be(EstadoEvidenciaInbound.Aceptada);
        evidencia.CausaRechazo.Should().BeNull();
    }

    private static EvidenciaInbound Aceptada()
    {
        var emision = new DateOnly(2026, 3, 1);
        return EvidenciaInbound.Registrar(
            new EvidenciaInbound.Procedencia(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()), Guid.NewGuid(),
            new EvidenciaInbound.Sujeto(Guid.NewGuid(), "Ana Pérez", "12345678Z"), emision, emision.AddYears(1),
            soloConclusionAptitud: false, conclusion: null,
            new EvidenciaInbound.ArchivoCopiado($"{Guid.NewGuid():N}/copia.pdf", new string('a', 64)), Guid.NewGuid(), DateTime.UtcNow);
    }
}
