using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace CaeManager.Domain.Comunicaciones;

/// <summary>
/// Separa en un correo las citas que solo repiten un mensaje cuya alerta crítica ya se resolvió. Una cita cuenta como resuelta
/// únicamente si TODO su texto figura seguido en uno de esos mensajes; con una sola línea distinta, o si no se reconoce dónde
/// acaba, el correo se evalúa como texto nuevo. Tampoco se omite nada si el resto del correo dice que el caso se ha repetido.
/// </summary>
internal sealed partial class CitasDeAlerta
{
    private readonly List<(int Inicio, int Fin)> _resueltas = [];
    public string Texto { get; }

    public static bool PuedeContenerCitas(string html) =>
        CitaExplicita().IsMatch(html) || html.Contains(CabeceraOutlook, StringComparison.OrdinalIgnoreCase)
        || FinDeCabecera().IsMatch(html);

    public CitasDeAlerta(string html, IReadOnlyList<string>? mensajesResueltos)
    {
        html = SinSaltosDePresentacion(html);
        if (mensajesResueltos is not { Count: > 0 } || Reenvio().IsMatch(TextoPlano(html)))
        {
            Texto = TextoPlano(html);
            return;
        }

        var resueltos = mensajesResueltos.Select(m => $" {Compactar(TextoPlano(SinSaltosDePresentacion(m)).Split('\n'))} ").ToList();
        var conCitasExplicitas = CitaExplicita().IsMatch(html);
        var resultado = new StringBuilder(html.Length);
        var bloques = new Stack<bool>();
        var citas = 0;
        var divs = new Stack<bool>();
        var historial = false;
        var comparadas = 0;
        (int Nivel, int Inicio) tramo = (0, 0);
        var inicio = 0;
        foreach (Match etiqueta in BloqueDeCita().Matches(html))
        {
            AgregarBloque(html[inicio..etiqueta.Index]);
            inicio = etiqueta.Index + etiqueta.Length;
            var cierre = etiqueta.Value.StartsWith("</", StringComparison.Ordinal);
            if (etiqueta.Groups[1].Value.Equals("blockquote", StringComparison.OrdinalIgnoreCase))
            {
                // Una sangría sin marca no abre ni cierra una cita: su texto se compara junto al que la rodea.
                if (!cierre) bloques.Push(CitaMarcada().IsMatch(etiqueta.Value));
                var marcada = cierre ? bloques.TryPop(out var eraMarcada) && eraMarcada : bloques.Peek();
                if (!marcada) continue;
                CerrarTramo(0);
                // Lo que siga a una cita marcada puede ser una respuesta escrita debajo.
                historial = false;
                citas += cierre ? -1 : 1;
            }
            else if (!cierre)
                divs.Push(etiqueta.Value.Contains(CabeceraOutlook, StringComparison.OrdinalIgnoreCase));
            else if (divs.TryPop(out var eraCabecera) && eraCabecera)
            {
                CerrarTramo(0);
                historial = true;
            }
        }
        AgregarBloque(html[inicio..]);
        CerrarTramo(0);
        Texto = resultado.ToString();
        if (_resueltas.Count > 0 && Repeticion().IsMatch(TextoFueraDeCitasResueltas()))
            _resueltas.Clear();

        string TextoFueraDeCitasResueltas()
        {
            var fuera = new StringBuilder();
            var desde = 0;
            foreach (var (principio, fin) in _resueltas)
            {
                fuera.Append(Texto, desde, principio - desde).Append('\n');
                desde = fin;
            }
            return fuera.Append(Texto, desde, Texto.Length - desde).ToString();
        }

        void AgregarBloque(string bloque)
        {
            foreach (var linea in TextoPlano(bloque).Split('\n'))
            {
                var contenido = linea.Trim();
                if (contenido.Length > 0)
                {
                    var marcas = Marcas().Match(contenido).Value.Count(c => c == '>');
                    if (marcas > 0) historial = false;
                    // El nivel separa cada correo citado del que lo contiene. Cero: texto nuevo.
                    var nivel = citas > 0 ? citas + marcas : marcas > 0 ? marcas : historial ? 1 : 0;
                    if (nivel != tramo.Nivel) CerrarTramo(nivel);
                }
                resultado.Append(linea).Append('\n');
                if (!conCitasExplicitas && CabeceraDeRespuesta().IsMatch(contenido))
                {
                    CerrarTramo(0);
                    historial = true;
                }
            }
        }

        void CerrarTramo(int siguiente)
        {
            if (tramo.Nivel > 0)
            {
                var cita = Compactar(resultado.ToString(tramo.Inicio, resultado.Length - tramo.Inicio).Split('\n'));
                if (cita.Length > 0 && ++comparadas <= MaximoCitasComparadas && resueltos.Any(r => r.Contains($" {cita} ", StringComparison.Ordinal)))
                    _resueltas.Add((tramo.Inicio, resultado.Length));
            }
            tramo = (siguiente, resultado.Length);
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

    /// <summary>Tope de citas que se comparan por correo: las siguientes se evalúan como texto nuevo.</summary>
    private const int MaximoCitasComparadas = 200;

    private const string CabeceraOutlook = "divRplyFwdMsg";

    private static string TextoPlano(string html) =>
        WebUtility.HtmlDecode(Etiqueta().Replace(html, m => Salto().IsMatch(m.Value) ? "\n" : " ")).ReplaceLineEndings("\n");

    // En HTML, un salto del código no se ve: sin quitarlo, el «>» que lo siga parecería el principio de una línea citada.
    private static string SinSaltosDePresentacion(string cuerpo) =>
        EtiquetaHtml().IsMatch(cuerpo) ? cuerpo.ReplaceLineEndings(" ") : cuerpo;

    // Sin las marcas «>» y con los espacios y saltos unificados: el mismo texto coincide aunque el cliente de correo lo recoloque.
    private static string Compactar(IEnumerable<string> lineas) =>
        Espacios().Replace(string.Join(' ', lineas.Select(l => Marcas().Replace(l.Trim(), string.Empty, 1))), " ").Trim();

    [GeneratedRegex(@"<[^>]*>", RegexOptions.None, 1000)]
    private static partial Regex Etiqueta();

    [GeneratedRegex(@"^</?(?:p|div|br|li|tr|hr|blockquote)\b", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex Salto();

    // Un correo de texto plano puede llevar «<ana@example.test>» o un enlace entre ángulos: solo cuentan etiquetas conocidas.
    [GeneratedRegex(@"</?(?:html|body|p|div|br|span|font|table|tr|td|ul|ol|li|hr|pre|blockquote|a|b|i|u|strong|em)(?:\s[^<>]*)?/?>", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex EtiquetaHtml();

    [GeneratedRegex(@"\s+", RegexOptions.None, 1000)]
    private static partial Regex Espacios();

    [GeneratedRegex(@"^(?:>[ \t]*)+", RegexOptions.None, 1000)]
    private static partial Regex Marcas();

    // Un <blockquote> sin marca de cita también es la sangría de un texto nuevo: no cuenta.
    [GeneratedRegex(@"<blockquote\b[^>]*(?:\bcite\b|gmail_quote)", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex CitaMarcada();

    [GeneratedRegex(@"<blockquote\b[^>]*(?:\bcite\b|gmail_quote)|&gt;|&#62;|(?:^|[\r\n>])[ \t]*>", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex CitaExplicita();

    [GeneratedRegex(@"escribió:|va escriure:|ha escrit:|wrote:", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex FinDeCabecera();

    [GeneratedRegex(@"</?(blockquote|div)\b[^>]*>", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex BloqueDeCita();

    // La hora distingue la cabecera que pone el cliente de correo de una frase como «El encargado nos escribió:».
    [GeneratedRegex(@"^(?=.*\b\d{1,2}[:.]\d{2}\b)(?:El .+ (?:escribió|va escriure|ha escrit)|On .+ wrote):$", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex CabeceraDeRespuesta();

    // «De nuevo» y «otra vez» no cuentan: «gracias de nuevo» es una respuesta corriente.
    [GeneratedRegex(@"\b(?:(?:ha|han)\s+vuelto|vuelven?|volvi(?:[óo]|eron)|(?:ha|han)\s+tornat|torna|tornen)\s+a\b|\bse\s+(?:(?:ha|han)\s+repetido|repiten?)\b|\bs['’](?:ha|han)\s+repetit\b", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex Repeticion();

    [GeneratedRegex(@"mensaje reenviado|missatge reenviat|forwarded message|begin forwarded", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex Reenvio();
}
