using CaeManager.Application.Inbound.CredencialesAcceso.Queries.ObtenerCarnesTec;
using CaeManager.Web.Reportes;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using QRCoder;

namespace CaeManager.Web.Features.Inbound.TenantTec.Servicios;

/// <summary>Los textos del carné, ya traducidos: el PDF no conoce el idioma.</summary>
public sealed record TextosCarnePdf(string Titulo, string Empresa, string Puesto, string Centros, string FechaDatos, string ValidoHasta, string Aviso);

/// <summary>
/// El PDF del carné de un Trabajador (tarjeta 40, AF-04): una página por QR firmado (uno, o uno por Centro si no caben, D-8)
/// con el nombre, el puesto, la Empresa, los Centros, la fecha de los datos y el último día que vale, y el aviso de que
/// descargarlo no registra la entrada. Se genera en el propio proceso (QRCoder en PNG, PDFsharp), sin servicio externo: el
/// token no sale de TALVEG más que dentro del PDF. Solo carnés disponibles: sin token no hay qué imprimir.
/// </summary>
public static class GeneradorPdfCarne
{
    private const double Margen = 56;
    private const double LadoQr = 230;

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

        foreach (var token in carne.Tokens)
        {
            var pagina = documento.AddPage();
            using var graficos = XGraphics.FromPdfPage(pagina);
            var y = Margen;

            void Linea(string texto, XFont fuente, XBrush color, double salto)
            {
                graficos.DrawString(texto, fuente, color, new XPoint(Margen, y));
                y += salto;
            }

            Linea(textos.Titulo, fuenteTitulo, XBrushes.Gray, 28);
            Linea(carne.TrabajadorNombre, fuenteNombre, XBrushes.Black, 24);
            if (carne.EmpresaNombre.Length > 0)
                Linea($"{textos.Empresa}: {carne.EmpresaNombre}", fuenteDato, XBrushes.Black, 16);
            if (!string.IsNullOrWhiteSpace(carne.Puesto))
                Linea($"{textos.Puesto}: {carne.Puesto}", fuenteDato, XBrushes.Black, 16);
            Linea($"{textos.Centros}: {string.Join(", ", carne.Centros)}", fuenteDato, XBrushes.Black, 24);

            using (var imagen = XImage.FromStream(new MemoryStream(Qr(token), writable: false)))
                graficos.DrawImage(imagen, Margen, y, LadoQr, LadoQr);
            y += LadoQr + 28;

            Linea(textos.FechaDatos, fuenteDato, XBrushes.Black, 16);
            Linea(textos.ValidoHasta, fuenteDato, XBrushes.Black, 24);
            Linea(textos.Aviso, fuenteAviso, XBrushes.Gray, 16);
        }

        using var flujo = new MemoryStream();
        documento.Save(flujo, false);
        return flujo.ToArray();
    }

    // Corrección M: el token cabe de sobra y el QR resiste algo de desgaste del papel.
    private static byte[] Qr(string token)
    {
        using var generador = new QRCodeGenerator();
        using var datos = generador.CreateQrCode(token, QRCodeGenerator.ECCLevel.M);
        return new PngByteQRCode(datos).GetGraphic(10);
    }
}
