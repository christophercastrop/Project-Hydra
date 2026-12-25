using CaeManager.Architecture.Tests.Soporte;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// El prefiltro solo puede descartar fuentes que Roslyn tampoco marcaría: cada forma de escribir un nombre que Roslyn
/// reconoce tiene que pasar, y una directiva que cambie el árbol también.
/// </summary>
public class PrefiltroDeFuentesTests
{
    private const string Nombre = "LectorBuscado";

    [Theory]
    [InlineData("class C { object F() => new LectorBuscado(); }")]
    [InlineData("class C { object F() => new @LectorBuscado(); }")]
    [InlineData("class C { object F() => new \\u004CectorBuscado(); }")]
    [InlineData("class C { object F() => new \\U0000004CectorBuscado(); }")]
    [InlineData("class C { object F() => new Lector\u00ADBuscado(); }")]
    [InlineData("class C { object F() => new Lector\u200DBuscado(); }")]
    [InlineData("class C { string F() => \"X.LectorBuscado\"; }")]
    [InlineData("class C { string F() => \"X.\\x004CectorBuscado\"; }")]
    [InlineData("class C { string F() => $\"X.\\u004CectorBuscado{1}\"; }")]
    [InlineData("class C { string F() => \"\"\"X.LectorBuscado\"\"\"; }")]
    public void Un_nombre_que_Roslyn_reconoce_nunca_se_descarta(string fuente)
    {
        CSharpSyntaxTree.ParseText(fuente).GetRoot().DescendantTokens()
            .Should().Contain(t => t.ValueText.Contains(Nombre, StringComparison.Ordinal), "control: Roslyn lee el nombre en esta forma");

        PrefiltroDeFuentes.PuedeNombrar(fuente, Nombre).Should().BeTrue();
        PrefiltroDeFuentes.PuedeNombrarAlguno(fuente, ["Otro", Nombre]).Should().BeTrue();
    }

    [Fact]
    public void Un_fuente_que_no_puede_nombrarlo_se_descarta()
    {
        const string fuente = "class C { string Año => \"\\n Lector\" + 'ñ'; }";

        PrefiltroDeFuentes.PuedeNombrar(fuente, Nombre).Should().BeFalse();
        PrefiltroDeFuentes.PuedeNombrarAlguno(fuente, ["Otro", Nombre]).Should().BeFalse();
    }

    [Theory]
    [InlineData("#if DEBUG\nclass C { }\n#endif", true)]
    [InlineData("  #  if !DEBUG\nclass C { }\n#endif", true)]
    [InlineData("#define DEBUG\nclass C { }", true)]
    [InlineData("#undef DEBUG\nclass C { }", true)]
    [InlineData("#nullable enable\n#pragma warning disable CS1591 // #123\nclass C { }", false)]
    public void Solo_una_directiva_condicional_puede_cambiar_el_arbol(string fuente, bool condicional) =>
        PrefiltroDeFuentes.TieneCompilacionCondicional(fuente).Should().Be(condicional);
}
