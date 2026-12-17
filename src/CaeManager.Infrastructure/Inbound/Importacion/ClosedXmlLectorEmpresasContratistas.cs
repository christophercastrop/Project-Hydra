using System.Globalization;
using System.Text;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.ImportarEmpresasContratistas;
using CaeManager.Infrastructure.Importacion;
using ClosedXML.Excel;
using Microsoft.Extensions.Options;

namespace CaeManager.Infrastructure.Inbound.Importacion;

/// <summary>
/// Lector del .xlsx de la importación de Empresas contratistas de Inbound (IN-34, parte 2). La primera hoja visible del libro,
/// con una fila de cabecera en la fila 1 que nombra las dos columnas, una sola vez cada una, en cualquier orden y con o sin
/// tildes: «CIF» (o «NIF», «CIF / NIF», «Identificación fiscal») y «Razón social». Cada fila siguiente con algún dato en esas dos columnas es una fila del
/// informe, con su número de fila en la hoja.
/// <para>
/// Antes de que ClosedXML abra nada pasa por <see cref="InspectorXlsxSeguro"/>, como el resto de lecturas de .xlsx subidos (bomba
/// de descompresión, topes de filas y celdas). Una celda se corta en <see cref="TopeCaracteresPorCelda"/> caracteres: lo bastante
/// por encima de la razón social más larga admitida para que el alta la rechace igual, y lo bastante corto para que el informe,
/// que devuelve lo leído, no repita kilobytes por fila.
/// </para>
/// <para>
/// Invariante «nada se descarta en silencio» (DCR-12): solo se saltan las filas sin ningún dato en las dos columnas; cualquier
/// otra fila llega a la importación, que la crea, la reutiliza o la rechaza con su motivo. Más filas que
/// <see cref="ImportarEmpresasContratistasCommand.MaximoFilas"/> rechazan el fichero entero, sin leer el resto.
/// </para>
/// </summary>
public sealed class ClosedXmlLectorEmpresasContratistas(IOptions<OpcionesLimitesImportacion>? limites = null)
    : ILectorEmpresasContratistasXlsx
{
    public const int TopeCaracteresPorCelda = 256;

    private const int FilaCabecera = 1;

    private static readonly HashSet<string> CabecerasCif = ["cif", "nif", "cif / nif", "cif/nif", "identificacion fiscal"];
    private const string CabeceraRazonSocial = "razon social";

    public IReadOnlyList<FilaEmpresaContratistaAImportar> Leer(Stream archivo)
    {
        InspectorXlsxSeguro.Verificar(archivo, limites?.Value);

        using var libro = new XLWorkbook(archivo);
        // La primera hoja que quien importa ve al abrir el libro: una hoja oculta delante no decide qué se importa.
        var hoja = libro.Worksheets.FirstOrDefault(h => h.Visibility == XLWorksheetVisibility.Visible)
            ?? throw new ArchivoRechazadoException("El archivo no tiene ninguna hoja visible.");

        int? columnaCif = null, columnaRazonSocial = null;
        foreach (var celda in hoja.Row(FilaCabecera).CellsUsed())
        {
            var identificador = EsColumnaFiscal(Texto(celda));
            if (identificador is not bool esCif)
                continue;

            // Dos columnas con la misma cabecera: elegir una sería descartar la otra en silencio.
            if (esCif ? columnaCif is not null : columnaRazonSocial is not null)
                throw new ArchivoRechazadoException(
                    "La primera fila nombra más de una vez la columna «CIF» o la columna «Razón social».");

            if (esCif) columnaCif = celda.Address.ColumnNumber;
            else columnaRazonSocial = celda.Address.ColumnNumber;
        }

        if (columnaCif is not { } cif || columnaRazonSocial is not { } razonSocial)
            throw new ArchivoRechazadoException(
                "La primera fila de la primera hoja visible tiene que nombrar las columnas «CIF» y «Razón social».");

        var filas = new List<FilaEmpresaContratistaAImportar>();
        var ultima = hoja.LastRowUsed()?.RowNumber() ?? FilaCabecera;
        for (var numero = FilaCabecera + 1; numero <= ultima; numero++)
        {
            var valorCif = Texto(hoja.Cell(numero, cif));
            var valorRazonSocial = Texto(hoja.Cell(numero, razonSocial));
            if (valorCif is null && valorRazonSocial is null)
                continue;

            if (filas.Count == ImportarEmpresasContratistasCommand.MaximoFilas)
                throw new ArchivoRechazadoException(
                    $"El archivo supera el máximo de {ImportarEmpresasContratistasCommand.MaximoFilas} filas por importación.");

            filas.Add(new FilaEmpresaContratistaAImportar(numero, valorCif, valorRazonSocial));
        }

        return filas;
    }

    private static string? Texto(IXLCell celda)
    {
        if (celda.IsEmpty()) return null;
        var texto = celda.GetString().Trim();
        if (texto.Length == 0) return null;
        return texto.Length > TopeCaracteresPorCelda ? texto[..TopeCaracteresPorCelda] : texto;
    }

    /// <summary>Identificación fiscal, razón social o columna desconocida.</summary>
    internal static bool? EsColumnaFiscal(string? texto)
    {
        var nombre = Normalizar(texto);
        return CabecerasCif.Contains(nombre) ? true : nombre == CabeceraRazonSocial ? false : null;
    }

    internal static string Normalizar(string? texto)
    {
        if (string.IsNullOrWhiteSpace(texto)) return string.Empty;
        var sinTildes = new StringBuilder(texto.Length);
        foreach (var caracter in texto.Normalize(NormalizationForm.FormD))
            if (CharUnicodeInfo.GetUnicodeCategory(caracter) != UnicodeCategory.NonSpacingMark)
                sinTildes.Append(caracter);
        return string.Join(' ', sinTildes.ToString().ToLowerInvariant()
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    }
}
