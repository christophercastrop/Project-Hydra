using CaeManager.Architecture.Tests.Soporte;
using FluentAssertions;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// Tras repintar, bUnit conserva el identificador en la referencia de Blazor pero lo pierde en el DOM.
/// Web.Tests compara el destino de FocusAsync con esa referencia. Aquí se verifica qué nodo la captura.
/// </summary>
public class ReferenciasDeFocoTrasRepintarTests
{
    [Theory]
    [InlineData("Inbound/AccesoFisico/Pages/PresentesEnPorteria.razor", "div", "data-zona=\"con-conexion\"", "_contenido")]
    [InlineData("Documentos/Pages/SubidaMasiva.razor", "li", "aria-labelledby=\"@nombreId\"", "item.Fila")]
    public void La_referencia_de_retorno_se_captura_en_el_destino_accesible(
        string pagina, string etiqueta, string atributo, string referencia)
    {
        var ruta = Path.Combine(MarcadoRazor.RaizDelRepositorio(), "src", "CaeManager.Web", "Features", pagina);
        var marcado = File.ReadAllText(ruta);
        var captura = $"@ref=\"{referencia}\"";
        marcado.Should().Contain(captura, Exactly.Once());
        var destino = MarcadoRazor.Aperturas(marcado, etiqueta)
            .Single(a => a.Texto.Contains(atributo, StringComparison.Ordinal));
        destino.Texto.Should().Contain(captura);
    }
}
