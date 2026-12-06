using CaeManager.Domain.Documentos;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Documentos;

/// <summary>
/// Alerta de titular de la Revisión IA (decisión de Chris, 2026-12-06), con los casos del piloto (nombres inventados,
/// CASOS-PILOTO-TEST-ALERTA-TITULAR-REVISION-IA-2026-12-06 en el repositorio de negocio): C1 otra persona, C2 el mismo
/// titular escrito de otra forma, C3 el alias, C7 sin nombre legible.
/// </summary>
public class CotejoTitularDocumentoTests
{
    [Fact]
    public void C1_el_a1_de_otra_persona_no_coincide() =>
        CotejoTitularDocumento.Cotejar("Hans Beispiel", "Petra Muster", null).Should().Be(ResultadoCotejoNombreTitular.NoCoincide);

    /// <summary>C2: mayúsculas, apellido delante con coma, diéresis transliterada, sin ella o con ella, y guion.</summary>
    [Theory]
    [InlineData("MUELLER SCHMIDT, JUERGEN")]
    [InlineData("MULLER SCHMIDT, JURGEN")]
    [InlineData("MUELLER SCHMIDT, JURGEN")]
    [InlineData("MÜLLER-SCHMIDT, JÜRGEN")]
    [InlineData("Jürgen Müller Schmidt")]
    [InlineData("jurgen muller-schmidt")]
    public void C2_el_mismo_titular_escrito_de_otra_forma_coincide(string leido) =>
        CotejoTitularDocumento.Cotejar(leido, "Jürgen Müller-Schmidt", null).Should().Be(ResultadoCotejoNombreTitular.Coincide);

    /// <summary>La transliteración vale en los dos sentidos: el nombre oficial dado de alta ya transliterado también casa.</summary>
    [Theory]
    [InlineData("JÜRGEN MÜLLER-SCHMIDT")]
    [InlineData("Juergen Mueller Schmidt")]
    public void C2_el_nombre_oficial_transliterado_coincide_con_la_dieresis(string leido) =>
        CotejoTitularDocumento.Cotejar(leido, "Juergen Mueller-Schmidt", null).Should().Be(ResultadoCotejoNombreTitular.Coincide);

    [Theory]
    [InlineData("GROSS, ANNA", "Anna Groß")]
    [InlineData("Ana Pérez López", "ANA PEREZ LOPEZ")]
    [InlineData("OBRIEN, SEAN", "Seán O'Brien")]
    [InlineData("MARIA CRUZ", "María de la Cruz")]
    public void La_eszett_y_las_tildes_se_normalizan(string leido, string oficial) =>
        CotejoTitularDocumento.Cotejar(leido, oficial, null).Should().Be(ResultadoCotejoNombreTitular.Coincide);

    [Fact]
    public void C3_el_nombre_del_alias_coincide_aunque_no_sea_el_oficial()
    {
        CotejoTitularDocumento.Cotejar("Pablo Pérez", "Pablo Ejemplo Pérez", "Pablo Pérez").Should().Be(ResultadoCotejoNombreTitular.Coincide);
        CotejoTitularDocumento.Cotejar("Pablo Pérez", "Pablo Ejemplo Pérez", null)
            .Should().Be(ResultadoCotejoNombreTitular.NoCoincide, "control: sin el alias, una palabra de menos no coincide");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(" , - ")]
    public void C7_sin_nombre_leido_no_hay_prueba_de_titular(string? leido) =>
        CotejoTitularDocumento.Cotejar(leido, "Petra Muster", "Petra M.").Should().Be(ResultadoCotejoNombreTitular.SinNombreLeido);

    /// <summary>Las partículas del piloto (von, de, del) no cuentan; el resto de palabras, sí, y en cualquier orden.</summary>
    [Theory]
    [InlineData("KLAUS VON BEISPIEL", "Klaus Beispiel")]
    [InlineData("Klaus Beispiel", "Klaus von Beispiel")]
    [InlineData("DEL CAMPO GARCIA, LUIS", "Luis del Campo García")]
    [InlineData("Luis de Campo Garcia", "Luis del Campo García")]
    public void Las_particulas_no_cuentan(string leido, string oficial) =>
        CotejoTitularDocumento.Cotejar(leido, oficial, null).Should().Be(ResultadoCotejoNombreTitular.Coincide);

    [Theory]
    [InlineData("Petra Muster Beispiel", "Petra Muster")]
    [InlineData("Petra", "Petra Muster")]
    [InlineData("Petra Muestra", "Petra Muster")]
    [InlineData("Muster Petra Muster", "Petra Muster")]
    public void Una_palabra_de_mas_de_menos_o_distinta_no_coincide(string leido, string oficial) =>
        CotejoTitularDocumento.Cotejar(leido, oficial, null).Should().Be(ResultadoCotejoNombreTitular.NoCoincide);

    /// <summary>Un nombre oficial o un alias que no se pueden normalizar (vacío, anonimizado, iniciales) no casan con nada.</summary>
    [Theory]
    [InlineData(" ", null)]
    [InlineData("Anonimizado 1a2b3c4d", null)]
    [InlineData("P. Muster", "P. M.")]
    public void Sin_nombre_oficial_ni_alias_cotejables_no_coincide(string oficial, string? alias) =>
        CotejoTitularDocumento.Cotejar("Petra Muster", oficial, alias).Should().Be(ResultadoCotejoNombreTitular.NoCoincide);

    /// <summary>Un nombre leído con iniciales o dígitos no prueba de quién es el documento.</summary>
    [Theory]
    [InlineData("P. Muster")]
    [InlineData("Petra Muster 1985")]
    public void Un_nombre_leido_con_iniciales_o_digitos_cuenta_como_no_leido(string leido) =>
        CotejoTitularDocumento.Cotejar(leido, "Petra Muster", null).Should().Be(ResultadoCotejoNombreTitular.SinNombreLeido);
}
