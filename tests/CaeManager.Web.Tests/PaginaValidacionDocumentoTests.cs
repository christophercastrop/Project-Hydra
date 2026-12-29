using System.Reflection;
using CaeManager.Web.Features.Inbound.Validacion.Pages;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Components.Web;

// Se mira el árbol de la página directamente: la clave de un componente no llega al HTML ni a bUnit.
#pragma warning disable BL0005, BL0006

namespace CaeManager.Web.Tests;

/// <summary>
/// La página de «Validación» monta su pantalla con una clave fija. En la navegación mejorada, una raíz interactiva sin clave se desecha
/// y se vuelve a crear en cuanto cambian sus parámetros: al pasar al siguiente documento se perdían el «Deshacer» y los plazos. bUnit
/// no monta raíces interactivas; aquí se mira lo que decide si se conserva, y el recorrido entero lo hace la E2E del recorrido demo.
/// </summary>
public class PaginaValidacionDocumentoTests
{
    [Fact]
    public void La_pantalla_lleva_la_misma_clave_en_todos_los_documentos_y_recibe_el_Id_de_cada_uno()
    {
        var (uno, otro) = (Guid.NewGuid(), Guid.NewGuid());

        var primera = Pantalla(uno);
        var segunda = Pantalla(otro);

        primera.Clave.Should().BeOfType<string>().Which.Should().NotBeNullOrEmpty("sin clave la raíz se vuelve a crear con cada Id");
        segunda.Clave.Should().Be(primera.Clave);
        (primera.Id, segunda.Id).Should().Be((uno, otro));
        primera.Modo.Should().BeOfType<InteractiveServerRenderMode>().Which.Prerender.Should().BeFalse();
    }

    private static (object? Clave, object? Id, IComponentRenderMode? Modo) Pantalla(Guid id)
    {
        var pagina = new PaginaValidacionDocumento { Id = id };
        using var arbol = new RenderTreeBuilder();
        typeof(PaginaValidacionDocumento).GetMethod("BuildRenderTree", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(pagina, [arbol]);
        var rango = arbol.GetFrames();
        var marcos = rango.Array.Take(rango.Count).ToList();
        var pantalla = marcos.Single(m => m.FrameType == RenderTreeFrameType.Component);
        pantalla.ComponentType.Should().Be<ValidacionDocumento>();
        return (pantalla.ComponentKey,
            marcos.Single(m => m.FrameType == RenderTreeFrameType.Attribute && m.AttributeName == nameof(ValidacionDocumento.Id)).AttributeValue,
            marcos.Single(m => m.FrameType == RenderTreeFrameType.ComponentRenderMode).ComponentRenderMode);
    }
}
