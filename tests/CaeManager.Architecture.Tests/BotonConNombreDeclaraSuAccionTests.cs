using System.Text.RegularExpressions;
using FluentAssertions;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// La traza de soporte copia el rótulo de un <c>&lt;Boton&gt;</c> salvo que declare <c>data-accion</c> (trazaSoporte.js).
/// Por eso un botón cuyo texto incluye un nombre lo declara. Solo mira lo escrito en el marcado: no ve un texto
/// calculado en un método ni el rótulo que un componente recibe por parámetro.
/// </summary>
public class BotonConNombreDeclaraSuAccionTests
{
    private static readonly Regex Botones = new(
        "<Boton\\b(?<atributos>(?:\"[^\"]*\"|=>|[^>\"])*?)(?<!/)>(?<contenido>.*?)</Boton>", RegexOptions.Singleline);

    // Cualquier expresión Razor o argumento de un localizador que lleve Nombre o RazonSocial. NombrePlantillaMaestra
    // es el nombre fijo de una plantilla, no el de una persona.
    private static readonly Regex Nombre = new(
        @"(?:\w+\[[^\]]*,|@)[^<\r\n]*?(?:Nombre(?!PlantillaMaestra)|RazonSocial)");

    // Un data-accion calculado podría llevar el mismo nombre que se quiere dejar fuera.
    private static readonly Regex AccionLiteral = new("data-accion=\"[^\"@]+\"");

    [Fact]
    public void Un_boton_que_pinta_un_nombre_declara_data_accion()
    {
        var raiz = new DirectoryInfo(AppContext.BaseDirectory);
        while (raiz is not null && !File.Exists(Path.Combine(raiz.FullName, "CaeManager.slnx"))) raiz = raiz.Parent;

        var conNombre = Directory
            .EnumerateFiles(Path.Combine(raiz!.FullName, "src", "CaeManager.Web"), "*.razor", SearchOption.AllDirectories)
            .SelectMany(f => Botones.Matches(File.ReadAllText(f)).Where(b => Nombre.IsMatch(b.Groups["contenido"].Value))
                .Select(b => (Fichero: Path.GetFileName(f), Declara: AccionLiteral.IsMatch(b.Groups["atributos"].Value))))
            .ToList();

        conNombre.Should().NotBeEmpty("control positivo: hay botones con nombres");
        conNombre.Where(b => !b.Declara).Select(b => b.Fichero).Should().BeEmpty();
    }
}
