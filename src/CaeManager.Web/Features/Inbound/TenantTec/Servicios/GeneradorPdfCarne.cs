using CaeManager.Application.Inbound.CredencialesAcceso.Queries.ObtenerCarnesTec;
using CaeManager.Web.Reportes;
using PdfSharp.Drawing;
using PdfSharp.Pdf;

namespace CaeManager.Web.Features.Inbound.TenantTec.Servicios;

/// <summary>Los textos del carné, ya traducidos: el PDF no conoce el idioma.</summary>
public sealed record TextosCarnePdf(
    string Titulo, string Empresa, string Puesto, string Centros, string FechaDatos,
    Func<DateOnly, string> ValidoHastaQr, string PorteriaComprueba, string Aviso, TextosTarjetaCarne Tarjeta);

/// <summary>Los textos propios de las dos caras de la tarjeta y la indicación para recortarla.</summary>
public sealed record TextosTarjetaCarne(
    string Nombre, string AccesoHasta, string CentrosYFin, Func<int, string> VariosCentros,
    string EmpresaContratista, string LlevaDocumento, string Pie, string Recortar);

/// <summary>Los datos que la tarjeta nunca corta.</summary>
public enum DatoDelCarne
{
    Nombre,
    Puesto,
    Empresa,
}

/// <summary>
/// Un dato que no se corta no cabe entero en la tarjeta con la letra mínima: el PDF no se genera y la pantalla dice cuál es.
/// Sin dato, lo que no cabe es un texto fijo.
/// </summary>
public sealed class TextoNoCabeEnElCarneException(DatoDelCarne? dato) : InvalidOperationException
{
    public DatoDelCarne? Dato { get; } = dato;
}

/// <summary>
/// El PDF del carné de un Trabajador (tarjeta 40, AF-04): una página por QR firmado (uno, o uno por Centro si no caben, D-8).
/// Si los nombres de los Centros de un QR no caben en una tarjeta, una página por Centro con ese mismo QR, que los firma todos.
/// Arriba, las dos caras de la tarjeta a tamaño real para recortar (<see cref="TarjetaCarne"/>, modelo «Todo delante»). Debajo,
/// los mismos datos sin recortar ningún nombre: la Empresa, el puesto, el fin de acceso de cada Centro cuando tiene fecha, la
/// fecha de los datos, el último día firmado del QR (junto a cada Centro si difiere), que la portería comprueba los documentos en
/// cada entrada y el aviso de que descargarlo no registra la entrada. El QR sale una sola vez por página. Se genera en el propio
/// proceso (la matriz del QR de QRCoder dibujada en vectores con PDFsharp), sin servicio externo: el token no sale de TALVEG más
/// que dentro del PDF. Solo carnés disponibles: sin token no hay qué imprimir.
/// </summary>
public static class GeneradorPdfCarne
{
    private const double Margen = 56;
    private const double SeparacionCaras = 24;

    /// <summary>
    /// Los Centros que firma el QR de la página <paramref name="indice"/>. Con un token por Centro (más Centros que el tope
    /// de un token, D-8) el orden de los tokens es el de los Centros y cada página enseña solo el suyo: si todas listaran
    /// todos, la portería de un Centro no sabría qué página enseñar. Con un solo token, la página lista todos.
    /// </summary>
    public static IReadOnlyList<CentroCarneTecDto> CentrosDeLaPagina(CarneTecDto carne, int indice) =>
        carne.Tokens.Count == 1 ? carne.Centros : [carne.Centros[indice]];

    private static IEnumerable<(string Token, IReadOnlyList<CentroCarneTecDto> Centros)> Paginas(
        XGraphics medidas, CarneTecDto carne, TextosTarjetaCarne textos)
    {
        for (var indice = 0; indice < carne.Tokens.Count; indice++)
        {
            var centros = CentrosDeLaPagina(carne, indice);
            IEnumerable<IReadOnlyList<CentroCarneTecDto>> tarjetas = new TarjetaCarne(medidas, carne, centros, textos).CabenLosCentros
                ? [centros]
                : centros.Select(c => (IReadOnlyList<CentroCarneTecDto>)[c]);
            foreach (var tarjeta in tarjetas)
                yield return (carne.Tokens[indice], tarjeta);
        }
    }

    public static byte[] Generar(CarneTecDto carne, TextosCarnePdf textos)
    {
        ArgumentNullException.ThrowIfNull(carne);
        ArgumentNullException.ThrowIfNull(textos);
        if (!carne.Disponible || carne.Tokens.Count == 0)
            throw new InvalidOperationException("Solo se genera el carné de una credencial disponible.");

        using var documento = new PdfDocument();
        documento.Info.Title = textos.Titulo;
        var fuenteTitulo = new XFont(EmbeddedFontResolver.NombreFuente, 11, XFontStyleEx.Regular);
        var fuenteNombre = new XFont(EmbeddedFontResolver.NombreFuente, 20, XFontStyleEx.Bold);
        var fuenteDato = new XFont(EmbeddedFontResolver.NombreFuente, 10, XFontStyleEx.Regular);
        var fuenteAviso = new XFont(EmbeddedFontResolver.NombreFuente, 9, XFontStyleEx.Italic);

        using var medidas = XGraphics.CreateMeasureContext(new XSize(TarjetaCarne.Ancho, TarjetaCarne.Alto),
            XGraphicsUnit.Point, XPageDirection.Downwards, documento.RenderEvents);
        foreach (var (token, centros) in Paginas(medidas, carne, textos.Tarjeta))
        {
            var pagina = documento.AddPage();
            var ancho = pagina.Width.Point - (2 * Margen);
            var lineas = new List<(string Texto, XFont Fuente, XBrush Color, double Y)>();
            var y = Margen;

            // Una línea de texto que no cabe en el ancho útil pasa a la siguiente: un carné impreso no puede perder Centros en silencio.
            void Linea(string texto, XFont fuente, XBrush color, double salto)
            {
                var tramos = Ajustar(medidas, texto, fuente, ancho);
                for (var i = 0; i < tramos.Count; i++)
                {
                    lineas.Add((tramos[i], fuente, color, y));
                    y += i < tramos.Count - 1 ? Math.Min(salto, fuente.Size * 1.3) : salto;
                }
            }

            Linea(textos.Titulo, fuenteTitulo, XBrushes.Gray, 20);
            var yTarjeta = y;
            y += TarjetaCarne.Alto + 20;
            Linea(textos.Tarjeta.Recortar, fuenteAviso, XBrushes.Gray, 32);

            Linea(carne.TrabajadorNombre, fuenteNombre, XBrushes.Black, 24);
            if (carne.EmpresaNombre.Length > 0)
                Linea($"{textos.Empresa}: {carne.EmpresaNombre}", fuenteDato, XBrushes.Black, 16);
            if (!string.IsNullOrWhiteSpace(carne.Puesto))
                Linea($"{textos.Puesto}: {carne.Puesto}", fuenteDato, XBrushes.Black, 16);
            var validezPorCentro = PresentacionTenantTec.MuestraValidezQrPorCentro(centros);
            // Sin el fin del contrato: puede ser posterior a la fecha que acepta el código, y el papel no promete más que él.
            var rotulos = centros.Select(centro => PresentacionTenantTec.CentroDelCarne(
                centro, rotuloFin: null, validezPorCentro ? textos.ValidoHastaQr : null));
            Linea($"{textos.Centros}: {string.Join(", ", rotulos)}", fuenteDato, XBrushes.Black, 24);

            Linea(textos.FechaDatos, fuenteDato, XBrushes.Black, 16);
            var validezComun = !validezPorCentro && centros.FirstOrDefault()?.ValidoHastaQr is { } hasta
                ? $"{textos.ValidoHastaQr(hasta)}. "
                : string.Empty;
            Linea(validezComun + textos.PorteriaComprueba, fuenteDato, XBrushes.Black, 24);
            Linea(textos.Aviso, fuenteAviso, XBrushes.Gray, 16);

            var altoNecesario = y + Margen;
            if (altoNecesario > pagina.Height.Point)
                pagina.Height = XUnit.FromPoint(altoNecesario);

            using var graficos = XGraphics.FromPdfPage(pagina);
            foreach (var linea in lineas)
                graficos.DrawString(linea.Texto, linea.Fuente, linea.Color, new XPoint(Margen, linea.Y));
            var tarjeta = new TarjetaCarne(graficos, carne, centros, textos.Tarjeta);
            tarjeta.DibujarDelante(Margen, yTarjeta, token);
            tarjeta.DibujarDetras(Margen + TarjetaCarne.Ancho + SeparacionCaras, yTarjeta);
        }

        using var flujo = new MemoryStream();
        documento.Save(flujo, false);
        return flujo.ToArray();
    }

    /// <summary>Reparte el texto en líneas que caben en el ancho: por palabras y, si una palabra sola no cabe, por caracteres.</summary>
    public static IReadOnlyList<string> Ajustar(XGraphics graficos, string texto, XFont fuente, double ancho)
    {
        var lineas = new List<string>();
        var actual = string.Empty;
        foreach (var palabra in texto.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var candidata = actual.Length == 0 ? palabra : $"{actual} {palabra}";
            if (graficos.MeasureString(candidata, fuente).Width <= ancho)
            {
                actual = candidata;
                continue;
            }

            if (actual.Length > 0)
            {
                lineas.Add(actual);
                actual = string.Empty;
            }

            var resto = palabra;
            while (resto.Length > 1 && graficos.MeasureString(resto, fuente).Width > ancho)
            {
                var corte = resto.Length - 1;
                while (corte > 1 && graficos.MeasureString(resto[..corte], fuente).Width > ancho)
                    corte--;
                lineas.Add(resto[..corte]);
                resto = resto[corte..];
            }

            actual = resto;
        }

        if (actual.Length > 0)
            lineas.Add(actual);
        if (lineas.Count == 0)
            lineas.Add(string.Empty);
        return lineas;
    }
}
