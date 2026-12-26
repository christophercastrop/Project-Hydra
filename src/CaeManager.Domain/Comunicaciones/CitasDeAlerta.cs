using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace CaeManager.Domain.Comunicaciones;

internal sealed partial class CitasDeAlerta
{
    private readonly List<(int Inicio, int Fin)> _resueltas = [];
    public string Texto { get; }

    public static bool PuedeContenerCitas(string html) =>
        CitaExplicita().IsMatch(html) || FinDeCabecera().IsMatch(html);

    public CitasDeAlerta(string html, IReadOnlyList<string>? textosResueltos)
    {
        if (textosResueltos is not { Count: > 0 } || Reenvio().IsMatch(TextoPlano(html)))
        {
            Texto = TextoPlano(html);
            return;
        }

        // Se compara la línea completa, conservando puntuación, mayúsculas y acentos.
        var resueltas = textosResueltos.SelectMany(t => t.ReplaceLineEndings("\n").Split('\n'))
            .Select(Compactar).Where(l => l.Length > 0).ToHashSet(StringComparer.Ordinal);
        var resultado = new StringBuilder(html.Length);
        var conCitasExplicitas = CitaExplicita().IsMatch(html);
        var nivelCita = 0;
        var divs = new Stack<bool>();
        var historial = false;
        var inicio = 0;
        foreach (Match etiqueta in BloqueDeCita().Matches(html))
        {
            AgregarBloque(html[inicio..etiqueta.Index]);
            inicio = etiqueta.Index + etiqueta.Length;
            var cierre = etiqueta.Value.StartsWith("</", StringComparison.Ordinal);
            if (etiqueta.Groups[1].Value.Equals("blockquote", StringComparison.OrdinalIgnoreCase))
                nivelCita = cierre ? Math.Max(0, nivelCita - 1) : nivelCita + 1;
            else if (cierre)
            {
                if (divs.TryPop(out var eraCita) && eraCita) nivelCita--;
            }
            else
            {
                var esCita = etiqueta.Value.Contains("gmail_quote", StringComparison.OrdinalIgnoreCase);
                divs.Push(esCita);
                if (esCita) nivelCita++;
                if (etiqueta.Value.Contains("divRplyFwdMsg", StringComparison.OrdinalIgnoreCase)) historial = true;
            }
        }
        AgregarBloque(html[inicio..]);
        Texto = resultado.ToString();

        void AgregarBloque(string bloque)
        {
            foreach (var linea in TextoPlano(bloque).ReplaceLineEndings("\n").Split('\n'))
            {
                var contenido = linea.TrimStart();
                var citada = nivelCita > 0 || historial || contenido.StartsWith('>');
                if (citada && resueltas.Contains(Compactar(contenido)))
                    _resueltas.Add((resultado.Length, resultado.Length + linea.Length));
                if (!conCitasExplicitas && CabeceraDeRespuesta().IsMatch(contenido)) historial = true;
                resultado.Append(linea).Append('\n');
            }
        }
    }

    // Las coincidencias de cada expresión llegan en orden. Solo se omite una que cabe entera
    // en una cita resuelta. Las demás conservan su propio contexto entre citas.
    public string? Fragmento(int inicio, int fin, ref int indiceCita)
    {
        while (indiceCita < _resueltas.Count && _resueltas[indiceCita].Fin <= inicio) indiceCita++;
        if (indiceCita < _resueltas.Count && _resueltas[indiceCita].Inicio <= inicio && fin <= _resueltas[indiceCita].Fin)
            return null;

        var desde = Math.Max(inicio - 150, indiceCita == 0 ? 0 : _resueltas[indiceCita - 1].Fin);
        var siguiente = indiceCita;
        while (siguiente < _resueltas.Count && _resueltas[siguiente].Inicio < fin) siguiente++;
        var hasta = siguiente < _resueltas.Count ? _resueltas[siguiente].Inicio : Texto.Length;
        return Texto.Substring(desde, Math.Min(4000, hasta - desde));
    }

    private static string TextoPlano(string html) =>
        WebUtility.HtmlDecode(Etiqueta().Replace(html, m => Salto().IsMatch(m.Value) ? "\n" : " "));

    private static string Compactar(string linea) => Espacios().Replace(linea, " ").Trim().TrimStart('>', ' ');

    [GeneratedRegex(@"<[^>]*>", RegexOptions.None, 1000)]
    private static partial Regex Etiqueta();

    [GeneratedRegex(@"^</?(?:p|div|br|li|tr|hr|blockquote)\b", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex Salto();

    [GeneratedRegex(@"\s+", RegexOptions.None, 1000)]
    private static partial Regex Espacios();

    [GeneratedRegex(@"<blockquote\b|gmail_quote|divRplyFwdMsg|&gt;|&#62;|(?:^|[\r\n>])\s*>", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex CitaExplicita();

    [GeneratedRegex(@"escribió:|va escriure:|ha escrit:|wrote:", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex FinDeCabecera();

    [GeneratedRegex(@"</?(blockquote|div)\b[^>]*>", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex BloqueDeCita();

    [GeneratedRegex(@"^(?:El .+ (?:escribió|va escriure|ha escrit)|On .+ wrote):\s*$", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex CabeceraDeRespuesta();

    [GeneratedRegex(@"mensaje reenviado|missatge reenviat|forwarded message|begin forwarded", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex Reenvio();
}
