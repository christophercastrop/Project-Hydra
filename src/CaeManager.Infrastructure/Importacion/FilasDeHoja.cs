using ClosedXML.Excel;

namespace CaeManager.Infrastructure.Importacion;

/// <summary>
/// Recorrido de las filas de una hoja de importación. Una fila en blanco no termina la hoja: se salta y la lectura sigue.
/// Se miran solo las columnas que la plantilla lee, porque una columna calculada (un total, una caducidad) puede estar
/// arrastrada muy por debajo de los datos.
/// </summary>
internal static class FilasDeHoja
{
    /// <summary>Las filas, en orden y desde <paramref name="primeraFila"/>, con texto en alguna de las columnas leídas.</summary>
    public static IEnumerable<int> ConContenido(IXLWorksheet hoja, int primeraFila, IReadOnlyCollection<int> columnas) =>
        hoja.RowsUsed(XLCellsUsedOptions.Contents)
            .Select(f => f.RowNumber())
            .Where(fila => fila >= primeraFila && columnas.Any(c => TextoCelda(hoja.Cell(fila, c)) is not null))
            .Order();

    /// <summary>Lo que trae la fila, resumido: describe en la lista de omitidas una fila que no tiene nombre.</summary>
    public static string Texto(IXLWorksheet hoja, int fila, IEnumerable<int> columnas)
    {
        var texto = string.Join(" ", columnas.Select(c => TextoCelda(hoja.Cell(fila, c))).Where(t => t is not null));
        return texto.Length == 0 ? "(fila sin nombre)" : Resumir(texto);
    }

    /// <summary>Un valor demasiado largo no se repite entero en la lista de filas omitidas.</summary>
    public static string Resumir(string texto) => texto.Length <= 80 ? texto : texto[..80] + "…";

    public static string? TextoCelda(IXLCell celda)
    {
        if (celda.IsEmpty()) return null;
        var texto = celda.GetString().Trim();
        return string.IsNullOrWhiteSpace(texto) ? null : texto;
    }
}