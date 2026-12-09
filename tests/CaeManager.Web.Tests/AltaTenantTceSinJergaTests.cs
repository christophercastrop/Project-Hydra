using System.Globalization;
using System.Resources;
using System.Text.RegularExpressions;
using CaeManager.Web.Features.Inbound.Plataforma.Recursos;
using FluentAssertions;

namespace CaeManager.Web.Tests;

/// <summary>
/// Norma de Chris del 2026-11-19 (D2): ninguna jerga interna (Tenant, TCE, TEC, Inbound, Outbound, Asignación de Operación)
/// llega al usuario final. Fija el alta de Plataforma de Valida: ningún texto de recurso, en español ni en catalán,
/// dice esos términos y las dos lenguas tienen las mismas claves. La pantalla pintada se fija en AltaTenantTceTests.
/// </summary>
public class AltaTenantTceSinJergaTests
{
    // Jerga interna (D2): los términos de modelo, los nombres de enum (De1A10…) y la Asignación de Operación en ambas lenguas
    // (con apóstrofo recto o tipográfico), más las dos fórmulas que no están aprobadas como rótulo.
    private static readonly Regex Jerga = new(
        @"\b(Tenants?|TCE|TEC|Inbound|Outbound)\b|De\d+A\d+|Assignaci(ó|ón) d(e|’|&apos;|')\s?Operaci|Asignaci(ó|ón) de Operaci|propietario de los datos|propietari de les dades|encargo de la operación|encàrrec de l(’|&apos;|')operació",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // «Empresa gestionada» es solo el Tenant beneficiario (DN-8): el campo comercial, su ayuda y la confirmación.
    private static readonly string[] ClavesConEmpresaGestionada = ["CampoBeneficiario", "CampoBeneficiarioAyuda", "HechoTexto"];
    private static readonly ResourceManager Recursos = new(typeof(TextosAltaTenantTce));

    // El español es el recurso neutral (sin satélite es-ES).
    private static CultureInfo Cultura(string c) => c == "es-ES" ? CultureInfo.InvariantCulture : CultureInfo.GetCultureInfo(c);

    public static TheoryData<string> Culturas => new() { "es-ES", "ca-ES" };

    [Theory]
    [MemberData(nameof(Culturas))]
    public void Ningun_texto_de_recurso_del_alta_dice_jerga_interna(string cultura)
    {
        var conjunto = Recursos.GetResourceSet(Cultura(cultura), createIfNotExists: true, tryParents: false);
        conjunto.Should().NotBeNull();

        var textos = conjunto!.Cast<System.Collections.DictionaryEntry>()
            .Select(e => (Clave: (string)e.Key, Valor: e.Value as string ?? string.Empty))
            .ToList();

        textos.Should().NotBeEmpty();
        textos.Where(t => Jerga.IsMatch(t.Valor)).Select(t => $"{t.Clave}: {t.Valor}")
            .Should().BeEmpty("la jerga interna no llega al usuario final (D2, 2026-11-19)");
    }

    [Fact]
    public void Las_dos_lenguas_tienen_las_mismas_claves()
    {
        string[] Claves(string cultura) => Recursos.GetResourceSet(Cultura(cultura), true, false)!
            .Cast<System.Collections.DictionaryEntry>().Select(e => (string)e.Key).Order().ToArray();

        Claves("ca-ES").Should().Equal(Claves("es-ES"));
    }
    [Theory]
    [MemberData(nameof(Culturas))]
    public void Empresa_gestionada_solo_nombra_al_Tenant_beneficiario(string cultura)
    {
        var usos = Recursos.GetResourceSet(Cultura(cultura), true, false)!.Cast<System.Collections.DictionaryEntry>()
            .Where(e => ((string)e.Value!).Contains("Empresa gestionada", StringComparison.Ordinal))
            .Select(e => (string)e.Key).Order().ToArray();

        usos.Should().Equal(ClavesConEmpresaGestionada.Order(), "el objetivo de la sesión se llama organización");
    }
}