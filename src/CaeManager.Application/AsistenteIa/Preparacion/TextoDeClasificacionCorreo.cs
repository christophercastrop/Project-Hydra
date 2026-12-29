using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace CaeManager.Application.AsistenteIa.Preparacion;

/// <summary>Texto de la conversación que se envía para clasificar el correo.</summary>
public static partial class TextoDeClasificacionCorreo
{
    public static string? ParaIntencion(string asuntoYCuerpo) =>
        PrepararAcotado([(string.Empty, asuntoYCuerpo)], 12_000)?.Texto;

    /// <summary>Prepara un correo para detectar gestiones o visitas, o redactar una respuesta.</summary>
    public static TextoEnmascarado PrepararParaDeteccion(
        string cuerpo, IEnumerable<string> camposDeLaRespuesta, int longitudMaxima)
    {
        var vacio = new TextoEnmascarado(string.Empty, []);
        try
        {
            var correo = PrepararMensaje((string.Empty, cuerpo), vacio);
            // «trabajadorId12345678Z» solo se reconoce tras retirar el campo. Hay que
            // conservar todas las cifras hasta entonces, aunque crucen el corte final.
            var limpio = EnmascaradorIdentificadores.NeutralizarCampos(correo, camposDeLaRespuesta);
            var texto = limpio.Texto == correo.Texto ? limpio.Texto : OcultarDocumentosResiduales(limpio.Texto);
            return ConMarcadoresVisibles(limpio, Recortar(texto, longitudMaxima));
        }
        catch (RegexMatchTimeoutException)
        {
            return vacio;
        }
    }

    /// <summary>Conserva los caracteres completos que caben en el fragmento.</summary>
    public static string Recortar(string cuerpo, int longitudMaxima)
    {
        if (cuerpo.Length <= longitudMaxima)
            return cuerpo;
        var corte = longitudMaxima - (char.IsHighSurrogate(cuerpo[longitudMaxima - 1]) ? 1 : 0);
        return cuerpo[..corte];
    }

    /// <summary>
    /// Recibe los mensajes en orden cronológico y presenta primero el más reciente. El recorte
    /// se aplica tras enmascarar los identificadores y conserva el principio de cada mensaje. Pasado
    /// <paramref name="plazo"/>, se queda con los mensajes que ya ha leído.
    /// </summary>
    public static TextoEnmascarado? PrepararAcotado(
        IReadOnlyList<(string Encabezado, string Cuerpo)> mensajes, int longitudMaxima, TimeSpan? plazo = null)
    {
        var reloj = Stopwatch.StartNew();
        var preparado = new TextoEnmascarado(string.Empty, []);
        var textos = new List<string>();
        try
        {
            foreach (var mensaje in mensajes.TakeLast(MensajesQueSeLeen).Reverse())
            {
                preparado = PrepararMensaje(mensaje, preparado);
                if (preparado.Texto.Length > 0)
                    textos.Add(preparado.Texto);
                if (reloj.Elapsed >= (plazo ?? PlazoDelHilo))
                    break;
            }
        }
        catch (RegexMatchTimeoutException) when (textos.Count > 0)
        {
            // El que no se puede analizar es más antiguo que los ya leídos: bastan estos.
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }

        if (textos.Count == 0)
            return null;

        var trozos = new List<string>();
        var libre = longitudMaxima;
        for (var i = 0; i < textos.Count && (libre >= MinimoPorMensaje || libre >= textos[i].Length); i++)
        {
            var anteriores = textos.Skip(i + 1).Sum(t => t.Length + SeparadorDeMensajes.Length);
            trozos.Add(Recortar(textos[i], Math.Max(libre / 2, libre - anteriores)));
            libre -= trozos[i].Length + SeparadorDeMensajes.Length;
        }

        return ConMarcadoresVisibles(preparado, string.Join(SeparadorDeMensajes, trozos));
    }

    private static TextoEnmascarado ConMarcadoresVisibles(TextoEnmascarado preparado, string texto) =>
        new(texto, preparado.Identificadores.Where(x => texto.Contains(x.Marcador, StringComparison.Ordinal)).ToList());

    private static TextoEnmascarado PrepararMensaje((string Encabezado, string Cuerpo) mensaje, TextoEnmascarado previo)
    {
        var (cuerpo, cortado) = TextoPlanoDeCorreoEntrante.ConCosturas(mensaje.Cuerpo);
        cuerpo = Normalizado(cuerpo);
        if (cuerpo.Length > TopeDelTextoAEnmascarar)
            (cuerpo, cortado) = (Recortar(cuerpo, TopeDelTextoAEnmascarar), true);

        cuerpo = Enmascarado(cuerpo, cortado ? MargenTrasElCorte : 0).Trim();
        if (string.IsNullOrWhiteSpace(cuerpo))
            return previo with { Texto = string.Empty };

        var encabezado = Enmascarado(Normalizado(TextoPlanoDeCorreoEntrante.ConCosturas(mensaje.Encabezado).Texto));
        return previo with { Texto = encabezado.Length > 0 ? $"{encabezado}\n{cuerpo}" : cuerpo };

        string Enmascarado(string texto, int margenFinal = 0)
        {
            previo = EnmascaradorIdentificadores.EnmascararConCosturas(
                previo, texto, DocumentosResiduales, DocumentoOculto, margenFinal);
            return NeutralizadorTextoExterno.RetirarMarcas(previo.Texto);
        }
    }

    private static string Normalizado(string texto) =>
        TextoPlanoDeCorreoEntrante.ColapsarEspacios(NeutralizadorTextoExterno.Neutralizar(
            NeutralizadorTextoExterno.RepararSustitutos(texto).Normalize(NormalizationForm.FormKC), [])).Trim();

    private static IEnumerable<(int Inicio, int Longitud)> DocumentosResiduales(string texto) =>
        RegexDocumentoResidual().Matches(texto)
            .Where(m => OcultarSiEsDocumento(m) == DocumentoOculto)
            .Select(m => (m.Index, m.Length));

    public static string OcultarDocumentosResiduales(string texto) =>
        RegexDocumentoResidual().Replace(texto, OcultarSiEsDocumento);

    private static string OcultarSiEsDocumento(Match coincidencia)
    {
        if (coincidencia.Groups["clave"].Success)
            return DocumentoOculto;

        // Se conservan las fechas seguidas de una palabra de una letra, como «20-10-2026 a las 9».
        return RegexFecha().IsMatch(coincidencia.Value) ? coincidencia.Value : DocumentoOculto;
    }

    [GeneratedRegex(@"^(?i:[xyz])?[\s.\-]*(?:\d{1,2}[./\-]\d{1,2}[./\-](?:19|20)\d{2}|(?:19|20)\d{2}[./\-]\d{1,2}[./\-]\d{1,2})(?!\d)", RegexOptions.None, 1000)]
    private static partial Regex RegexFecha();

    // Acota la suma de un hilo largo, que se analiza al ingerir el correo.
    private static readonly TimeSpan PlazoDelHilo = TimeSpan.FromSeconds(2);

    private const int MensajesQueSeLeen = 20;
    private const int MinimoPorMensaje = 200;
    private const int TopeDelTextoAEnmascarar = 48_000;
    private const int MargenTrasElCorte = 64;

    private const string SeparadorDeMensajes = "\n\n";

    /// <summary>Lo que queda en el sitio de un documento de identidad que solo reconoce la segunda pasada.</summary>
    private const string DocumentoOculto = "[DOC_OCULTO]";

    // Con DNI, NIF o NIE la letra final es opcional. Se admiten espacios, puntos, guiones y rayas entre cifras.
    [GeneratedRegex(
        @"(?<![\p{L}\p{N}])(?:"
        + @"(?<clave>(?i:dni|nif|nie))(?:[\s.:\-‐-―−]|(?i:[nº°o]))" + "{0,5}" + @"(?i:[xyz])?[\s.\-‐-―−]{0,2}[0-9](?:[\s.\-‐-―−]{0,2}[0-9]){6,7}(?:[\s.\-‐-―−]{0,3}(?i:[a-z]))?"
        + @"|(?i:[xyz])?[\s.\-‐-―−]{0,2}[0-9](?:[\s.\-‐-―−]{0,2}[0-9]){6,7}[\s.\-‐-―−]{0,3}(?i:[a-z])"
        + @")(?![\p{L}\p{N}])",
        RegexOptions.None, 1000)]
    private static partial Regex RegexDocumentoResidual();
}
