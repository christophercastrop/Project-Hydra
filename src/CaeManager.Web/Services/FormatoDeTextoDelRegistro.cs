using System.Buffers;
using System.Globalization;
using Serilog;
using Serilog.Configuration;
using Serilog.Events;
using Serilog.Formatting;
using Serilog.Formatting.Display;

namespace CaeManager.Web.Services;

/// <summary>
/// El formato de las dos salidas de texto del registro, la consola y el fichero. Cada evento es una línea que empieza en la
/// primera columna; si lleva excepción, su traza va debajo, con sangría. Los saltos, los caracteres de control y las
/// marcas de formato se escriben con su código (<c>\n</c>, <c>\u001B</c>): un evento, una línea.
/// <para>Seq no pasa por aquí: recibe las propiedades de cada evento, no texto.</para>
/// </summary>
public sealed class FormatoDeTextoDelRegistro(string plantillaDeLinea) : ITextFormatter
{
    // Las cabeceras que Serilog pone por defecto a cada salida.
    private const string LineaDeConsola = "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj}";
    public const string LineaDeFichero = "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Message:lj}";

    private const string Sangria = "    ";

    // Control, separadores de línea y de párrafo, y marcas de formato (las que cambian el sentido de lectura, el espacio de
    // ancho cero...).
    private static readonly SearchValues<char> NoSeVen = SearchValues.Create(
        [.. Enumerable.Range(0, char.MaxValue + 1).Select(c => (char)c).Where(c => char.GetUnicodeCategory(c)
            is UnicodeCategory.Control or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator
            or UnicodeCategory.Format)]);

    private readonly MessageTemplateTextFormatter _linea = new(plantillaDeLinea);

    /// <summary>Añade las dos salidas de texto, con este formato en las dos.</summary>
    public static LoggerConfiguration Escribir(LoggerSinkConfiguration salidas, string rutaDelFichero) => salidas
        .Console(new FormatoDeTextoDelRegistro(LineaDeConsola))
        .WriteTo.File(
            new FormatoDeTextoDelRegistro(LineaDeFichero), rutaDelFichero,
            rollingInterval: RollingInterval.Day, retainedFileCountLimit: 31);

    public void Format(LogEvent logEvent, TextWriter output)
    {
        using var linea = new StringWriter();
        _linea.Format(logEvent, linea);
        EscribirVisible(linea.ToString(), output);
        output.WriteLine();

        if (logEvent.Exception?.ToString() is not { } traza)
            return;

        // Solo separan líneas los saltos con los que se escribe una traza; los demás se ven con su código.
        foreach (var tramo in traza.AsSpan().Split('\n'))
        {
            var lineaDeTraza = traza.AsSpan(tramo);
            output.Write(Sangria);
            EscribirVisible(lineaDeTraza is [.. var sinRetorno, '\r'] ? sinRetorno : lineaDeTraza, output);
            output.WriteLine();
        }
    }

    private static void EscribirVisible(ReadOnlySpan<char> texto, TextWriter output)
    {
        while (texto.IndexOfAny(NoSeVen) is var siguiente and >= 0)
        {
            output.Write(texto[..siguiente]);
            output.Write(texto[siguiente] switch
            {
                '\n' => @"\n",
                '\r' => @"\r",
                '\t' => @"\t",
                var otro => $@"\u{(int)otro:X4}",
            });
            texto = texto[(siguiente + 1)..];
        }

        output.Write(texto);
    }
}
