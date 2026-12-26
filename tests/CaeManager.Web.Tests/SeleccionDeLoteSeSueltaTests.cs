using FluentAssertions;

namespace CaeManager.Web.Tests;

/// <summary>
/// Trinquete: toda pantalla con barra de lote suelta la selección al pedir otra lista y al fallar su lectura.
/// Es una comprobación de texto, no de comportamiento (ese está en la partial LoteTrasFallo de Vehículos): evita que
/// una pantalla nueva con <c>BarraAccionesLote</c> nazca sin ello.
/// </summary>
public class SeleccionDeLoteSeSueltaTests
{
    [Fact]
    public void Toda_pantalla_con_barra_de_lote_suelta_la_seleccion_al_recargar_y_al_fallar()
    {
        var carpeta = new DirectoryInfo(AppContext.BaseDirectory);
        while (carpeta is not null && !File.Exists(Path.Combine(carpeta.FullName, "CaeManager.slnx")))
            carpeta = carpeta.Parent;
        var pantallas = Directory
            .EnumerateFiles(Path.Combine(carpeta!.FullName, "src", "CaeManager.Web", "Features"), "*.razor", SearchOption.AllDirectories)
            .Where(f => File.ReadAllText(f).Contains("<BarraAccionesLote"))
            .ToList();

        pantallas.Should().HaveCountGreaterThanOrEqualTo(9, "control: el recorrido encuentra las pantallas");
        foreach (var pantalla in pantallas)
        {
            var codigo = File.ReadAllText(pantalla + ".cs");
            var llamadas = codigo.Split("SoltarSeleccionDeLote();").Length - 1;
            llamadas.Should().BeGreaterThanOrEqualTo(2, $"{Path.GetFileName(pantalla)} la suelta al recargar y al fallar");
        }
    }
}
