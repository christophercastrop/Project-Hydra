using Bunit;
using CaeManager.Domain.Documentos;
using FluentAssertions;

namespace CaeManager.Web.Tests;

/// <summary>El destino de «de la fila a la ficha» (DDL-084) y lo que el módulo no puede hacer.</summary>
public partial class Trabajador360Gen2Tests
{
    [Fact]
    public void La_cabecera_marca_una_sola_superficie_un_solo_nombre_y_un_solo_estado()
    {
        var id = Guid.NewGuid();
        var mediador = Registrar(new MediatorFalso());
        mediador.Detalles[id] = Detalle(id, "Javier", "Salas Moreno");
        mediador.Centros[id] = [];
        mediador.Filas[id] = FilaDelListado(id, EstadoDocumento.Vencido);

        var cut = Renderizar(id);

        var cabecera = cut.FindAll("[data-viaje=\"ficha\"]").Should().ContainSingle().Subject;
        cabecera.QuerySelectorAll("[data-viaja=\"nombre\"]").Should().ContainSingle().Which.TagName.Should().Be("H1", "el foco va al h1 y es él quien viaja");
        cabecera.QuerySelectorAll("[data-viaja=\"estado\"]").Should().ContainSingle();
    }

    [Fact]
    public void El_modulo_se_carga_usa_los_tokens_y_no_guarda_nada_en_el_navegador()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "CaeManager.slnx"))) dir = Path.GetDirectoryName(dir);
        var web = Path.Combine(dir!, "src", "CaeManager.Web");
        var js = File.ReadAllText(Path.Combine(web, "wwwroot", "js", "viaje-ficha.js"));

        File.ReadAllText(Path.Combine(web, "Components", "App.razor")).Should().Contain("js/viaje-ficha.js");
        js.Should().Contain("--motion-transition").And.Contain("--ease-fluid").And.Contain("--motion-base").And.Contain("prefers-reduced-motion: reduce");
        js.Should().NotContain("sessionStorage").And.NotContain("localStorage").And.NotContain("document.cookie")
            .And.NotContain("preventDefault", "la navegación es la del enlace").And.NotContain("cloneNode", "nada se duplica para el lector de pantalla");
    }
}