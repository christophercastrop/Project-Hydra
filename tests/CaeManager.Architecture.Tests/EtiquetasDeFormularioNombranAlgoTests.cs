using System.Text.RegularExpressions;
using CaeManager.Architecture.Tests.Soporte;
using FluentAssertions;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// Un <c>&lt;label&gt;</c> que no envuelve su campo ni lo señala con <c>for</c> no nombra nada: a la vista parece el rótulo del
/// campo, pero un lector de pantalla llega al campo sin nombre y pulsar el rótulo no lo enfoca. Lo mismo un buscador que solo
/// lleva <c>Placeholder</c>, que desaparece al escribir. Formas válidas:
/// <list type="bullet">
/// <item><c>for</c> con el <c>id</c> del campo, o el campo dentro del <c>&lt;label&gt;</c>;</item>
/// <item>para un grupo (radios, casillas, zona de archivo) o un dato de solo lectura, <c>id</c> en el <c>&lt;label&gt;</c> y
/// <c>role="group" aria-labelledby</c> con ese <c>id</c> en su contenedor;</item>
/// <item>en un <c>CampoTexto</c> sin rótulo visible, <c>aria-label</c>.</item>
/// </list>
/// <para>
/// <b>Lo que no ve.</b> Que el <c>id</c> del <c>for</c> exista: puede ponerlo un componente hijo. Y <c>Features/Inbound</c> y
/// <c>Features/Comunicaciones</c> quedan fuera de la medida mientras otras líneas de trabajo cambian sus formularios: ahí la
/// regla vale igual, pero esta prueba no la vigila.
/// </para>
/// </summary>
public class EtiquetasDeFormularioNombranAlgoTests
{
    private static readonly string[] FueraDeLaMedida =
        ["src/CaeManager.Web/Features/Inbound/", "src/CaeManager.Web/Features/Comunicaciones/"];

    private static readonly Regex CampoDentro = new(@"<(?:input|select|textarea|Input[A-Z]\w*|Campo[A-Z]\w*)(?=[\s>/])", RegexOptions.Compiled);
    private static readonly Regex AtributoFor = new(@"\sfor\s*=", RegexOptions.Compiled);
    private static readonly Regex AtributoId = new(@"\sid\s*=\s*""", RegexOptions.Compiled);
    private static readonly Regex AtributoLabelledby = new(@"\saria-labelledby\s*=\s*""", RegexOptions.Compiled);
    private static readonly Regex RolDeGrupo = new(@"\srole\s*=\s*""(?:group|radiogroup)""", RegexOptions.Compiled);
    private static readonly Regex Nombre = new(@"\s(?:Etiqueta|aria-label|aria-labelledby)\s*=", RegexOptions.Compiled);
    private static readonly Regex Marcador = new(@"\sPlaceholder\s*=", RegexOptions.Compiled);

    [Fact]
    public void Ningun_label_queda_suelto()
    {
        var ficheros = Ficheros();
        ficheros.Sum(f => MarcadoRazor.Elementos(f.Contenido, "label").Count)
            .Should().BeGreaterThan(20, "si el recorrido no viera etiquetas, «ninguna suelta» valdría por vacío");

        ficheros.SelectMany(f => LabelsSueltos(f.Contenido).Select(l => $"{f.Ruta}: {l}"))
            .Should().BeEmpty("un <label> lleva for, envuelve su campo o da nombre a un role=\"group\" con aria-labelledby");
    }

    [Fact]
    public void Ningun_CampoTexto_se_nombra_solo_con_su_Placeholder()
    {
        var ficheros = Ficheros();
        ficheros.Sum(f => MarcadoRazor.Aperturas(f.Contenido, "CampoTexto").Count(a => Marcador.IsMatch(a.Texto)))
            .Should().BeGreaterThan(5, "si el recorrido no viera buscadores, «ninguno sin nombre» valdría por vacío");

        ficheros.SelectMany(f => SoloConPlaceholder(f.Contenido).Select(c => $"{f.Ruta}: {c}"))
            .Should().BeEmpty("el marcador desaparece al escribir: hace falta Etiqueta o aria-label");
    }

    [Theory]
    [InlineData("<label>PDF</label><InputFile />", 1)]
    [InlineData("<label id=\"x\">PDF</label><InputFile />", 1)]
    [InlineData("<div aria-labelledby=\"x\"><label id=\"x\">PDF</label></div>", 1)]
    [InlineData("<div role=\"group\" aria-labelledby=\"x\"><label id=\"x\">PDF</label></div>", 0)]
    [InlineData("<div role=\"group\" aria-labelledby=\"@($\"{_id}-r\")\"><label id=\"@($\"{_id}-r\")\">@E</label></div>", 0)]
    [InlineData("<label for=\"x\">PDF</label><InputFile id=\"x\" />", 0)]
    [InlineData("<label><input type=\"radio\" /> Uno</label>", 0)]
    public void El_detector_distingue_un_label_suelto_de_uno_que_nombra(string razor, int sueltos) =>
        LabelsSueltos(razor).Should().HaveCount(sueltos);

    [Theory]
    [InlineData("<CampoTexto Placeholder=\"Buscar\" />", 1)]
    [InlineData("<CampoTexto aria-label=\"Buscar\" Placeholder=\"Buscar\" />", 0)]
    [InlineData("<CampoTexto Etiqueta=\"Nombre\" Placeholder=\"Ana\" />", 0)]
    public void El_detector_distingue_un_buscador_sin_nombre(string razor, int sinNombre) =>
        SoloConPlaceholder(razor).Should().HaveCount(sinNombre);

    private static List<(string Ruta, string Contenido)> Ficheros() =>
        MarcadoRazor.LeerRazorDeLaWeb()
            .Where(f => !FueraDeLaMedida.Any(p => f.Ruta.StartsWith(p, StringComparison.Ordinal)))
            .Select(f => (f.Ruta, LimpiadorDeComentarios.Quitar(f.Contenido, razor: true)))
            .ToList();

    private static List<string> LabelsSueltos(string razor) =>
        MarcadoRazor.Elementos(razor, "label")
            .Where(l => !AtributoFor.IsMatch(l.Apertura) && !CampoDentro.IsMatch(l.Cuerpo) && !NombraUnGrupo(razor, l.Apertura))
            .Select(l => l.Apertura + l.Cuerpo.Trim())
            .ToList();

    private static List<string> SoloConPlaceholder(string razor) =>
        MarcadoRazor.Aperturas(razor, "CampoTexto")
            .Where(a => Marcador.IsMatch(a.Texto) && !Nombre.IsMatch(a.Texto))
            .Select(a => a.Texto)
            .ToList();

    /// <summary>
    /// El <c>id</c> del rótulo sale en el <c>aria-labelledby</c> de algún elemento con rol de grupo del fichero, literal o dentro de una
    /// expresión. Sin rol, un <c>&lt;div&gt;</c> no toma nombre accesible.
    /// </summary>
    private static bool NombraUnGrupo(string razor, string apertura)
    {
        var id = AtributoId.Match(apertura);
        if (!id.Success) return false;

        var valor = MarcadoRazor.ValorDeComillas(apertura, id.Index + id.Length);
        // @($"{_id}-rotulo") y @(x ? null : $"{_id}-rotulo") comparten la cadena interpolada.
        var nucleo = Regex.Match(valor, @"\$""[^""]*""") is { Success: true } cadena ? cadena.Value : valor;
        return MarcadoRazor.Aperturas(razor, @"[a-zA-Z]\w*")
            .Where(a => RolDeGrupo.IsMatch(a.Texto))
            .Select(a => (a.Texto, Atributo: AtributoLabelledby.Match(a.Texto)))
            .Where(a => a.Atributo.Success)
            .Select(a => MarcadoRazor.ValorDeComillas(a.Texto, a.Atributo.Index + a.Atributo.Length))
            .Any(destino => destino == valor || (nucleo != valor && destino.Contains(nucleo, StringComparison.Ordinal)));
    }
}
