using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Trabajadores;
using CaeManager.Infrastructure.Importacion;
using ClosedXML.Excel;
using Microsoft.Extensions.Options;

namespace CaeManager.Infrastructure.Inbound.Importacion;

/// <summary>IN-34. La Empresa propia se selecciona fuera del fichero. Las cuatro columnas se leen como texto.</summary>
public sealed class LectorTrabajadoresTec(IOptions<OpcionesLimitesImportacion>? limites = null)
{
    public static IReadOnlyList<FilaTrabajadorTec> LeerCsv(ReadOnlySpan<byte> archivo, char separador) =>
        LectorCsvInbound.Leer(archivo, separador, 4, ImportarTrabajadoresTecCommand.MaximoFilas, Cabecera);

    public IReadOnlyList<FilaTrabajadorTec> LeerXlsx(Stream archivo)
    {
        InspectorXlsxSeguro.Verificar(archivo, limites?.Value);
        using var libro = new XLWorkbook(archivo);
        var visibles = libro.Worksheets.Where(h => h.Visibility == XLWorksheetVisibility.Visible).Take(2).ToList();
        if (visibles is not [var hoja])
            throw new ArchivoRechazadoException("Deja una única hoja visible con los Trabajadores.");
        var filas = new List<FilaTrabajadorTec>();
        var leerFila = Cabecera(Campos(hoja.Row(1)).Select(c => c ?? "").ToArray());
        foreach (var fila in hoja.RowsUsed().Where(f => f.RowNumber() > 1))
        {
            var campos = Campos(fila);
            if (campos.All(string.IsNullOrWhiteSpace))
                continue;
            if (filas.Count == ImportarTrabajadoresTecCommand.MaximoFilas)
                throw new ArchivoRechazadoException("El archivo supera el máximo de 1000 filas de datos.");
            filas.Add(leerFila(fila.RowNumber(), campos));
        }
        return filas;
    }

    private static string?[] Campos(IXLRow fila)
    {
        var campos = new string?[4];
        foreach (var celda in fila.CellsUsed())
        {
            var indice = celda.Address.ColumnNumber - 1;
            if (indice >= campos.Length || celda.HasFormula || celda.DataType != XLDataType.Text)
                throw new ArchivoRechazadoException($"Revisa la fila {fila.RowNumber()}. Usa cuatro columnas de texto sin fórmulas.");
            var texto = celda.GetString().Trim();
            if (texto.Length > ClosedXmlLectorEmpresasContratistas.TopeCaracteresPorCelda || texto.Any(char.IsControl))
                throw new ArchivoRechazadoException($"Revisa la fila {fila.RowNumber()}. Usa hasta 256 caracteres por celda y una línea por dato.");
            campos[indice] = texto.Length == 0 ? null : texto;
        }
        return campos;
    }

    private static Func<int, string?[], FilaTrabajadorTec> Cabecera(string[] campos)
    {
        var titulos = campos.Select(ClosedXmlLectorEmpresasContratistas.Normalizar).ToArray();
        var nombre = Array.IndexOf(titulos, "nombre");
        var apellidos = Array.IndexOf(titulos, "apellidos");
        var documento = Array.FindIndex(titulos, t => t is "documento" or "documento de identidad" or "dni" or "dni/nie/pasaporte");
        var contratacion = Array.FindIndex(titulos, t => t is "contratacion" or "tipo de contratacion");
        if (nombre < 0 || apellidos < 0 || documento < 0 || contratacion < 0)
            throw new ArchivoRechazadoException("Incluye una vez cada columna en la primera fila. Nombre, Apellidos, Documento y Tipo de contratación.");
        return (numero, valores) => new(numero, valores[nombre], valores[apellidos], valores[documento], valores[contratacion]);
    }
}
