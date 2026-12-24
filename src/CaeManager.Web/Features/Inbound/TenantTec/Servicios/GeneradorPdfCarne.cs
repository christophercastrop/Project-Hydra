using CaeManager.Application.Inbound.CredencialesAcceso.Queries.ObtenerCarnesTec;
using CaeManager.Web.Reportes;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using QRCoder;

namespace CaeManager.Web.Features.Inbound.TenantTec.Servicios;

/// <summary>Los textos del carné, ya traducidos: el PDF no conoce el idioma.</summary>
public sealed record TextosCarnePdf(
    string Titulo, string Empresa, string Puesto, string Centros, string FechaDatos, string FinAcceso,
    Func<DateOnly, string> ValidoHastaQr, string PorteriaComprueba, string Aviso);

/// <summary>
/// El PDF del carné de un Trabajador (tarjeta 40, AF-04): una página por QR firmado (uno, o uno por Centro si no caben, D-8)
/// con el nombre, el puesto, la Empresa, el fin de acceso de cada Centro cuando tiene fecha, la fecha de los datos,
/// el último día firmado del QR (junto a cada Centro si difiere), que la portería comprueba los documentos en cada entrada y el
/// aviso de que descargarlo no registra la entrada. Se genera en el propio proceso (la matriz del QR de QRCoder dibujada en vectores con PDFsharp), sin servicio externo: el
/// token no sale de TALVEG más que dentro del PDF. Solo carnés disponibles: sin token no hay qué imprimir.
/// </summary>
public static class GeneradorPdfCarne
{
    private const double Margen = 56;
    private const double LadoQr = 230;

    /// <summary>
    /// Los Centros que firma el QR de la página <paramref name="indice"/>. Con un token por Centro (más Centros que el tope
    /// de un token, D-8) el orden de los tokens es el de los Centros y cada página enseña solo el suyo: si todas listaran
    /// todos, la portería de un Centro no sabría qué página enseñar. Con un solo token, la página lista todos.
    /// </summary>
    public static IReadOnlyList<CentroCarneTecDto> CentrosDeLaPagina(CarneTecDto carne, int indice) =>
        carne.Tokens.Count == 1 ? carne.Centros : [carne.Centros[indice]];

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

        for (var indice = 0; indice < carne.Tokens.Count; indice++)
        {
            var pagina = documento.AddPage();
            using var medidas = XGraphics.CreateMeasureContext(new XSize(pagina.Width.Point, pagina.Height.Point),
                XGraphicsUnit.Point, XPageDirection.Downwards, documento.RenderEvents);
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

            Linea(textos.Titulo, fuenteTitulo, XBrushes.Gray, 28);
            Linea(carne.TrabajadorNombre, fuenteNombre, XBrushes.Black, 24);
            if (carne.EmpresaNombre.Length > 0)
                Linea($"{textos.Empresa}: {carne.EmpresaNombre}", fuenteDato, XBrushes.Black, 16);
            if (!string.IsNullOrWhiteSpace(carne.Puesto))
                Linea($"{textos.Puesto}: {carne.Puesto}", fuenteDato, XBrushes.Black, 16);
            var centros = CentrosDeLaPagina(carne, indice);
            var validezPorCentro = PresentacionTenantTec.MuestraValidezQrPorCentro(centros);
            var rotulos = centros.Select(centro => PresentacionTenantTec.CentroDelCarne(
                centro, textos.FinAcceso, validezPorCentro ? textos.ValidoHastaQr : null));
            Linea($"{textos.Centros}: {string.Join(", ", rotulos)}", fuenteDato, XBrushes.Black, 24);

            var yQr = y;
            y += LadoQr + 28;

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
            DibujarQr(graficos, carne.Tokens[indice], Margen, yQr);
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

    // El QR va en vectores, un rectángulo por cada tramo de módulos negros de una fila: nítido al imprimir y sin pasar por
    // ningún decodificador de imagen (el PNG paletizado de QRCoder no lo lee PDFsharp). La matriz ya trae la zona de
    // silencio. Corrección M: el token cabe de sobra y el QR resiste algo de desgaste del papel.
    private static void DibujarQr(XGraphics graficos, string token, double x, double y)
    {
        using var generador = new QRCodeGenerator();
        using var datos = generador.CreateQrCode(token, QRCodeGenerator.ECCLevel.M);
        var matriz = datos.ModuleMatrix;
        var lado = LadoQr / matriz.Count;
        for (var fila = 0; fila < matriz.Count; fila++)
        {
            var modulos = matriz[fila];
            var columna = 0;
            while (columna < modulos.Count)
            {
                if (!modulos[columna])
                {
                    columna++;
                    continue;
                }

                var inicio = columna;
                while (columna < modulos.Count && modulos[columna])
                    columna++;
                graficos.DrawRectangle(XBrushes.Black, x + (inicio * lado), y + (fila * lado), (columna - inicio) * lado, lado);
            }
        }
    }
}
