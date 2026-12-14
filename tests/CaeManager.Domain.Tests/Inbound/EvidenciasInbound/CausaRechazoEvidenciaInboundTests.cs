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
    public void El_rechazo_posterior_no_admite_causas_desconocidas_ni_Incompleto(CausaRechazoEvidenciaInbound causa)
    {
        var evidencia = Aceptada();

        var accion = () => evidencia.Rechazar(causa, "No se lee.", Guid.NewGuid(), DateTime.UtcNow);

        accion.Should().Throw<ArgumentException>().WithParameterName("causa");
        evidencia.Estado.Should().Be(EstadoEvidenciaInbound.Aceptada);
        evidencia.CausaRechazo.Should().BeNull();
    }

    [Theory]
    [InlineData("Contrato")]
    [InlineData("TenantOrigen")]
    [InlineData("Tipo")]
    [InlineData("Autor")]
    [InlineData("Huella")]
    [InlineData("Emision")]
    [InlineData("Vencimiento")]
    [InlineData("SoloConclusion")]
    [InlineData("Documento")]
    [InlineData("Estado")]
    public void Incompleto_no_se_materializa_si_el_veredicto_no_corresponde_o_esta_deshecho(string diferencia)
    {
        var ahora = DateTime.UtcNow;
        var emision = new DateOnly(2026, 3, 1);
        var vencimiento = emision.AddYears(1);
        var autor = Guid.NewGuid();
        var tipo = Guid.NewGuid();
        var origen = new EvidenciaInbound.Procedencia(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        // En solo conclusión ambas huellas son nulas para que la comparación de huellas no oculte la de aptitud.
        var soloConclusion = diferencia == "SoloConclusion";
        var archivo = soloConclusion ? null : new EvidenciaInbound.ArchivoCopiado("copia.pdf", new string('a', 64));
        var objeto = new VeredictoInbound.Objeto(
            diferencia == "Contrato" ? Guid.NewGuid() : origen.ContratoAccesoId,
            diferencia == "TenantOrigen" ? Guid.NewGuid() : origen.TenantOrigenId,
            diferencia == "Documento" ? Guid.NewGuid() : origen.DocumentoOrigenId,
            diferencia == "Huella" ? new string('b', 64) : archivo?.HuellaSha256,
            diferencia == "Tipo" ? Guid.NewGuid() : tipo,
            diferencia == "Emision" ? emision.AddDays(1) : emision,
            diferencia == "Vencimiento" ? vencimiento.AddDays(1) : vencimiento);
        var veredicto = VeredictoInbound.Rechazar(objeto, ViaVeredictoInbound.Manual,
            CausaRechazoEvidenciaInbound.Incompleto, "Falta un anexo. El segundo.",
            diferencia == "Autor" ? Guid.NewGuid() : autor, ahora);
        if (diferencia == "Estado")
            veredicto.Deshacer(autor, ahora);

        var registrar = () => EvidenciaInbound.Registrar(origen, tipo,
            new EvidenciaInbound.Sujeto(Guid.NewGuid(), "Ana Pérez", "12345678Z"), emision, vencimiento,
            soloConclusion, soloConclusion ? ConclusionAptitud.Apto : null, archivo, autor, ahora.AddSeconds(11), veredictoPrevio: veredicto);

        registrar.Should().Throw<InvalidOperationException>().WithMessage(diferencia == "Estado"
            ? "Solo un veredicto en su ventana se materializa."
            : "La evidencia no corresponde al veredicto previo.");
        veredicto.EvidenciaId.Should().BeNull();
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
