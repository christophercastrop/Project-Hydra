using System.Globalization;
using System.Text;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.ImportarEmpresasContratistas;
using CaeManager.Infrastructure.Importacion;
using ClosedXML.Excel;
using Microsoft.Extensions.Options;

namespace CaeManager.Infrastructure.Inbound.Importacion;

/// <summary>
/// Lector del .xlsx de la importación de Empresas contratistas de Inbound. La primera hoja visible del libro,
/// con cabeceras únicas en cualquier orden. Si faltan CNAE u Organización SPA, la validación informa por fila.
/// El número de fila coincide con el de la hoja.
/// <para>
/// Antes de que ClosedXML abra nada pasa por <see cref="InspectorXlsxSeguro"/>, como el resto de lecturas de .xlsx subidos (bomba
/// de descompresión, topes de filas y celdas). Una celda se corta en <see cref="TopeCaracteresPorCelda"/> caracteres: lo bastante
/// por encima de la razón social más larga admitida para que el alta la rechace igual, y lo bastante corto para que el informe,
/// que devuelve lo leído, no repita kilobytes por fila.
/// </para>
/// <para>
/// Solo se saltan las filas sin ningún dato en las columnas reconocidas. Cualquier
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

        var columnas = new ColumnasAltaEmpresa();
        foreach (var celda in hoja.Row(FilaCabecera).CellsUsed())
            columnas.Registrar(Texto(celda), celda.Address.ColumnNumber);
        columnas.Comprobar();

        var filas = new List<FilaEmpresaContratistaAImportar>();
        var ultima = hoja.LastRowUsed()?.RowNumber() ?? FilaCabecera;
        for (var numero = FilaCabecera + 1; numero <= ultima; numero++)
        {
            var fila = columnas.Leer(numero, indice => Texto(hoja.Cell(numero, indice)));
            if (fila is { Cif: null, RazonSocial: null, Cnae: null, OrganizacionSpa: null })
                continue;

            if (filas.Count == ImportarEmpresasContratistasCommand.MaximoFilas)
                throw new ArchivoRechazadoException(
                    $"El archivo supera el máximo de {ImportarEmpresasContratistasCommand.MaximoFilas} filas por importación.");

            filas.Add(fila);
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

    internal sealed class ColumnasAltaEmpresa
    {
        private readonly Dictionary<string, int> _indices = [];

        public void Registrar(string? rotulo, int indice, bool exigirConocida = false)
        {
            var nombre = Normalizar(rotulo);
            var clave = nombre switch
            {
                _ when CabecerasCif.Contains(nombre) => "cif",
                CabeceraRazonSocial => CabeceraRazonSocial,
                "cnae" => "cnae",
                "organizacion spa" or "spa" or "servicio de prevencion ajeno" => "organizacion spa",
                _ => null
            };
            if (clave is null)
            {
                if (exigirConocida)
                    throw new ArchivoRechazadoException("Revisa las columnas del CSV. Usa CIF, Razón social, CNAE y Organización SPA.");
                return;
            }
            if (!_indices.TryAdd(clave, indice))
                throw new ArchivoRechazadoException("La primera fila nombra más de una vez una columna del alta.");
        }

        public void Comprobar()
        {
            if (!_indices.ContainsKey("cif") || !_indices.ContainsKey(CabeceraRazonSocial))
                throw new ArchivoRechazadoException("La primera fila debe incluir «CIF» y «Razón social».");
        }

        public FilaEmpresaContratistaAImportar Leer(int fila, Func<int, string?> texto)
        {
            string? Campo(string nombre) => _indices.TryGetValue(nombre, out var indice) ? texto(indice) : null;
            return new(fila, Campo("cif"), Campo(CabeceraRazonSocial), Campo("cnae"), Campo("organizacion spa"));
        }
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
