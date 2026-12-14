using System.Collections;
using System.Globalization;
using System.Resources;
using System.Text.RegularExpressions;
using CaeManager.Web.Features.Inbound.Plataforma.Recursos;
using CaeManager.Web.Features.Plataforma.Recursos;
using FluentAssertions;

namespace CaeManager.Web.Tests;

public class AcreditarTenantTecSinJergaTests
{
    private static readonly Regex Jerga = new(
        @"\b(Tenants?|TCE|TEC|Inbound|Outbound)\b|De\d+A\d+|Assignaci(ó|ón) d(e|’|&apos;|')\s?Operaci|Asignaci(ó|ón) de Operaci|propietario de los datos|propietari de les dades|encargo de la operación|encàrrec de l(’|&apos;|')operació",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly ResourceManager Recursos = new(typeof(TextosAcreditarTenantTec));

    // El español es el recurso neutral. No aceptar una traducción ausente por la caída al neutral.
    private static ResourceSet Conjunto(ResourceManager recursos, string cultura) =>
        recursos.GetResourceSet(cultura == "es-ES" ? CultureInfo.InvariantCulture : CultureInfo.GetCultureInfo(cultura),
            createIfNotExists: true, tryParents: false)!;

    [Theory]
    [InlineData("es-ES")]
    [InlineData("ca-ES")]
    public void La_pantalla_y_su_enlace_no_muestran_jerga_interna(string cultura)
    {
        var textos = Conjunto(Recursos, cultura).Cast<DictionaryEntry>()
            .ToDictionary(e => (string)e.Key, e => (string)e.Value!);
        textos.Should().NotBeEmpty();
        textos.Add("EnlaceAcreditarTenantTec", Conjunto(new ResourceManager(typeof(TextosPlataforma)), cultura)
            .GetString("EnlaceAcreditarTenantTec")!);

        textos.Values.Should().OnlyContain(t => !string.IsNullOrWhiteSpace(t));
        textos.Where(t => Jerga.IsMatch(t.Value)).Select(t => t.Key).Should().BeEmpty();
    }

    [Fact]
    public void Las_dos_lenguas_tienen_las_mismas_claves()
    {
        string[] Claves(string cultura) => Conjunto(Recursos, cultura).Cast<DictionaryEntry>()
            .Select(e => (string)e.Key).Order().ToArray();

        Claves("ca-ES").Should().Equal(Claves("es-ES"));
    }
}
