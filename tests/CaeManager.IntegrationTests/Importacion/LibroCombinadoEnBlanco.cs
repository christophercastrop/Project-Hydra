using CaeManager.Infrastructure.Importacion;
using ClosedXML.Excel;

namespace CaeManager.IntegrationTests.Importacion;

/// <summary>La plantilla Combinada tal como se descarga, sin sus filas de ejemplo: rótulos y sitio de las columnas incluidos.</summary>
internal static class LibroCombinadoEnBlanco
{
    public static XLWorkbook Crear()
    {
        var plantilla = new ClosedXmlPlantillaCombinadaService(
            new CentrosQueryContextFalso(), new EmpresasQueryContextFalso(), new TrabajadoresQueryContextFalso(), new LimiteEmpresaPropiaSinAplicar()).GenerarPlantilla();
        var libro = new XLWorkbook(new MemoryStream(plantilla));
        foreach (var hoja in libro.Worksheets) hoja.Row(2).Clear(XLClearOptions.Contents);
        return libro;
    }
}
