using System.Text;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.ImportarEmpresasContratistas;
using Microsoft.VisualBasic.FileIO;

namespace CaeManager.Infrastructure.Inbound.Importacion;

/// <summary>IN-34. CSV UTF-8 de dos columnas. Solo prepara filas para el mismo comando que el Excel.</summary>
public static class LectorEmpresasContratistasCsv
{
    public const int MaximoBytes = 2 * 1024 * 1024;

    public static IReadOnlyList<FilaEmpresaContratistaAImportar> Leer(ReadOnlySpan<byte> archivo, char separador)
    {
        if (separador is not (';' or ',') || archivo.Length > MaximoBytes)
            throw new ArchivoRechazadoException("Usa coma o punto y coma y un CSV de hasta 2 MiB.");
        if (archivo.StartsWith(Encoding.UTF8.Preamble))
            archivo = archivo[Encoding.UTF8.Preamble.Length..];

        try
        {
            var texto = new UTF8Encoding(false, true).GetString(archivo);
            if (texto.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t')))
                throw new ArchivoRechazadoException("El CSV contiene caracteres de control.");
            using var fuente = new StringReader(texto);
            var cabecera = Campos(fuente.ReadLine() ?? "", separador, 1);
            var primera = ClosedXmlLectorEmpresasContratistas.EsColumnaFiscal(cabecera[0]);
            var segunda = ClosedXmlLectorEmpresasContratistas.EsColumnaFiscal(cabecera[1]);
            if (primera is null || segunda is null || primera == segunda)
                throw new ArchivoRechazadoException("La primera fila debe incluir «CIF» y «Razón social» una sola vez.");

            var filas = new List<FilaEmpresaContratistaAImportar>();
            var numero = 1;
            while (fuente.ReadLine() is { } linea)
            {
                numero++;
                if (numero > 5000)
                    throw new ArchivoRechazadoException("El CSV supera las 5000 líneas, incluidas las vacías.");
                var campos = Campos(linea, separador, numero);
                if (campos.All(string.IsNullOrWhiteSpace))
                    continue;
                if (filas.Count == ImportarEmpresasContratistasCommand.MaximoFilas)
                    throw new ArchivoRechazadoException($"El archivo supera el máximo de {ImportarEmpresasContratistasCommand.MaximoFilas} filas.");
                string? Valor(int i) => string.IsNullOrWhiteSpace(campos[i]) ? null : campos[i].Trim();
                filas.Add(new(numero, Valor(primera.Value ? 0 : 1), Valor(primera.Value ? 1 : 0)));
            }
            return filas;
        }
        catch (DecoderFallbackException)
        {
            throw new ArchivoRechazadoException("Guarda el CSV en UTF-8.");
        }
    }

    private static string[] Campos(string linea, char separador, int numero)
    {
        // Un registro por línea física. Una comilla sin cerrar nunca absorbe la fila siguiente.
        if (linea.Length > 1024)
            throw new ArchivoRechazadoException($"La fila {numero} supera los 1024 caracteres.");
        if (numero > 1 && string.IsNullOrWhiteSpace(linea))
            return [];
        try
        {
            using var parser = new TextFieldParser(new StringReader(linea));
            parser.SetDelimiters(separador.ToString());
            var campos = parser.ReadFields();
            if (campos is { Length: 2 } && campos.All(c => c.Length <= ClosedXmlLectorEmpresasContratistas.TopeCaracteresPorCelda))
                return campos;
        }
        catch (MalformedLineException)
        {
            throw new ArchivoRechazadoException($"Revisa las comillas de la fila {numero}.");
        }
        throw new ArchivoRechazadoException($"La fila {numero} debe tener dos campos de hasta 256 caracteres.");
    }
}
