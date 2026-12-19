using CaeManager.Domain.Centros;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Centros;

public class CentroAliasTests
{
    private static CentroAlias Crear(string texto) =>
        new(Guid.NewGuid(), texto, ClaseAliasCentro.OtroNombre, OrigenAliasCentro.Correo, Guid.NewGuid(), DateTime.UtcNow);

    [Theory]
    [InlineData("  Ctra. Nave-2 ", "CTRA NAVE 2")]
    [InlineData("Río Claro (Planta)", "RIO CLARO PLANTA")]
    [InlineData("P.T.R.", "P T R")]
    [InlineData("Planta 2ª Fase", "PLANTA 2A FASE")]
    [InlineData("Nave Nº 3", "NAVE NO 3")]
    [InlineData("...", "")]
    [InlineData(null, "")]
    public void Normaliza_en_palabras_sin_acentos_ni_signos(string? texto, string esperado) =>
        CentroAlias.Normalizar(texto).Should().Be(esperado);

    [Fact]
    public void Medio_emoji_no_es_un_nombre_y_no_rompe() => CentroAlias.Normalizar("Planta \ud83d").Should().BeEmpty();

    [Fact]
    public void Guarda_el_texto_recortado_tal_como_se_escribio()
    {
        var alias = Crear("  Río Claro ");

        alias.Texto.Should().Be("Río Claro");
        alias.TextoNormalizado.Should().Be("RIO CLARO");
    }

    [Theory]
    [InlineData("")]
    [InlineData(" - ")]
    [InlineData("A")]
    [InlineData("L. A")]
    public void Sin_letras_ni_numeros_suficientes_no_se_crea(string texto) =>
        FluentActions.Invoking(() => Crear(texto)).Should().Throw<ArgumentException>();

    [Fact]
    public void Exige_longitud_autor_y_Centro()
    {
        FluentActions.Invoking(() => Crear(new string('a', CentroAlias.LongitudMaximaTexto + 1))).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => new CentroAlias(Guid.Empty, "a", default, default, Guid.NewGuid(), DateTime.UtcNow)).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => new CentroAlias(Guid.NewGuid(), "a", default, default, Guid.Empty, DateTime.UtcNow)).Should().Throw<ArgumentException>();
    }
}
