using FluentAssertions;

namespace CaeManager.Web.Tests;

/// <summary>
/// En una ventana estrecha el contenido de un listado mide como mínimo 860 px para que las columnas se lean con desplazamiento.
/// Un listado vacío, con error o cargando no tiene columnas: con ese mínimo, su mensaje y su botón quedaban fuera de la pantalla.
/// bUnit no aplica CSS: esta prueba lee la hoja y fija la regla; cómo la pinta un navegador no lo comprueba.
/// </summary>
public class ListadoEstrechoSinTablaCssTests
{
    private const string Contenido = ".lista-design.lista-design .tarjeta-listado-contenido > ";

    [Theory]
    [InlineData(".estado-vacio")]
    [InlineData(".esqueleto-lista")]
    [InlineData(".esqueleto")]
    [InlineData(".esqueleto-anuncio")]
    public void Lo_que_no_es_tabla_no_hereda_el_ancho_minimo_de_las_columnas(string estado)
    {
        var css = Css();
        var general = css.IndexOf(Contenido + "* { min-width: 860px; }", StringComparison.Ordinal);
        general.Should().BeGreaterThan(0, "si la regla general cambia de forma, esta prueba tiene que cambiar con ella");

        var excepcion = css.IndexOf(Contenido + estado, general, StringComparison.Ordinal);
        excepcion.Should().BeGreaterThan(general, $"«{estado}» necesita su excepción, y detrás de la regla general");
        css[excepcion..css.IndexOf('}', excepcion)].Should().Contain("min-width: 0");
    }

    private static string Css()
    {
        var directorio = new DirectoryInfo(AppContext.BaseDirectory);
        while (directorio is not null && !File.Exists(Path.Combine(directorio.FullName, "CaeManager.slnx")))
            directorio = directorio.Parent;

        directorio.Should().NotBeNull("hay que encontrar la raíz del repositorio para leer el CSS");
        return File.ReadAllText(Path.Combine(directorio!.FullName, "src", "CaeManager.Web", "wwwroot", "css", "lista-design.css"));
    }
}
