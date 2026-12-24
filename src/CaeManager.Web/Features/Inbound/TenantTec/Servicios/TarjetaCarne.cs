using System.Globalization;
using CaeManager.Application.Inbound.CredencialesAcceso.Queries.ObtenerCarnesTec;
using CaeManager.Web.Reportes;
using PdfSharp.Drawing;
using QRCoder;

namespace CaeManager.Web.Features.Inbound.TenantTec.Servicios;

/// <summary>
/// Las dos caras de la tarjeta del carné, modelo «Todo delante»: cara, datos y QR en la misma cara, y los Centros detrás. Tarjeta
/// CR80 vertical a tamaño real, con todas las medidas en milímetros. No imprime ningún estado: el papel no puede saber si la
/// credencial sigue vigente, y lo dice el pie. Un texto que no cabe se reduce y, en el mínimo legible, se corta con puntos
/// suspensivos: el folio que rodea la tarjeta lo lleva entero.
/// </summary>
public sealed class TarjetaCarne(
    XGraphics graficos, CarneTecDto carne, IReadOnlyList<CentroCarneTecDto> centros, TextosTarjetaCarne textos)
{
    /// <summary>Con más Centros, varias tarjetas: cada Centro alarga el código y encoge sus módulos.</summary>
    public const int MaximoCentros = 5;

    /// <summary>Lado del QR con su zona de silencio, y hasta dónde puede crecer sin salirse de la franja.</summary>
    public const double LadoQrMm = 39;
    public const double LadoQrMaximoMm = 41.5;

    /// <summary>Umbral propuesto en el diseño, sin probar todavía con un lector.</summary>
    public const double ModuloMinimoMm = 0.5;

    private const double AnchoMm = 53.98;
    private const double AltoMm = 85.6;
    private const double PuntosPorMm = 72 / 25.4;
    private const double TextoMinimoMm = 2.1;

    public const double Ancho = AnchoMm * PuntosPorMm;
    public const double Alto = AltoMm * PuntosPorMm;

    private static readonly XColor Fuerte = XColor.FromArgb(0x1C, 0x2F, 0x7C);
    private static readonly XColor Claro = XColor.FromArgb(0xDD, 0xE5, 0xFF);
    private static readonly XBrush Tinta = new XSolidBrush(XColor.FromArgb(0x16, 0x1E, 0x27));
    private static readonly XBrush Gris = new XSolidBrush(XColor.FromArgb(0x46, 0x56, 0x6C));
    private static readonly XColor Borde = XColor.FromArgb(0xCB, 0xD5, 0xE1);

    private readonly XBrush _color = new XSolidBrush(Fuerte);

    /// <summary>39 mm, o lo que haga falta para que cada módulo llegue a <see cref="ModuloMinimoMm"/> mientras quepa en la franja.</summary>
    public static double LadoDelQrMm(int modulosPorLado) =>
        Math.Clamp(modulosPorLado * ModuloMinimoMm, LadoQrMm, LadoQrMaximoMm);

    public void DibujarDelante(double x, double y, string token)
    {
        var estado = AbrirCara(x, y);
        Emisor(3, 2.6, 2.5, _color, conBorde: true);
        Retrato();

        const double izquierda = 23.4;
        const double anchoDatos = AnchoMm - izquierda - 2;
        var yDatos = Parrafo(carne.TrabajadorNombre, 4.2, true, Tinta, izquierda, 15.8, anchoDatos, 2) + 0.6;
        if (!string.IsNullOrWhiteSpace(carne.Puesto))
            yDatos = Parrafo(carne.Puesto, 2.6, true, _color, izquierda, yDatos, anchoDatos, 2);
        if (carne.EmpresaNombre.Length > 0)
            Parrafo(carne.EmpresaNombre, 2.5, false, Gris, izquierda, yDatos, anchoDatos, 1);
        if (!string.IsNullOrEmpty(carne.DocumentoParcial))
        {
            var rotulo = Fuente(2.5, false);
            Texto(textos.Documento, rotulo, Gris, izquierda, 38.6);
            Texto(carne.DocumentoParcial.Replace("****", "···· "), Fuente(3.3, true), Tinta,
                izquierda + EnMm(graficos.MeasureString(textos.Documento, rotulo).Width) + 1, 38.6);
        }

        const double altoFranja = 44.6;
        Franja(AltoMm - altoFranja, altoFranja, desde: 0);
        Codigo(token);
        FechaDeAcceso();
        CerrarCara(estado);
    }

    public void DibujarDetras(double x, double y)
    {
        const double izquierda = 4;
        const double ancho = AnchoMm - (2 * izquierda);
        const double pieInferior = 78.2;
        var estado = AbrirCara(x, y);
        Franja(0, 28, desde: 0.5);
        Emisor(4, 4, 3, XBrushes.White, conBorde: false);

        var pie = Medir(textos.Pie, 2.5, false, ancho, 5);
        var documento = Medir(textos.LlevaDocumento, 2.5, false, ancho, 2);
        var yPie = pieInferior - pie.Alto;
        var yDocumento = yPie - documento.Alto - 1.2;

        var yCentros = Parrafo(textos.CentrosYFin, 2.7, true, _color, izquierda, 31, ancho, 1) + 0.4;
        var altoFila = Math.Min(4.4, (yDocumento - 1 - yCentros) / Math.Max(1, centros.Count));
        var letra = Math.Min(2.5, altoFila * 0.7);
        foreach (var centro in centros)
        {
            var fuente = Fuente(letra, false);
            var fecha = centro.ValidoHastaQr is { } hasta ? PresentacionTenantTec.Fecha(hasta) : string.Empty;
            var anchoFecha = EnMm(graficos.MeasureString(fecha, fuente).Width);
            Parrafo(centro.Nombre, letra, false, Tinta, izquierda, yCentros + 0.6, ancho - anchoFecha - 2, 1);
            Texto(fecha, fuente, Tinta, AnchoMm - izquierda - anchoFecha, yCentros + 0.6 + (letra * 0.95));
            yCentros += altoFila;
            graficos.DrawLine(new XPen(Borde, 0.5), Pt(izquierda), Pt(yCentros), Pt(AnchoMm - izquierda), Pt(yCentros));
        }

        Escribir(documento, false, Gris, izquierda, yDocumento);
        Escribir(pie, false, Gris, izquierda, yPie);

        graficos.DrawRectangle(_color, 0, Pt(AltoMm - 5.6), Ancho, Pt(5.6));
        var tira = Fuente(2.5, true);
        Texto(textos.Nombre, tira, XBrushes.White, (AnchoMm - EnMm(graficos.MeasureString(textos.Nombre, tira).Width)) / 2, AltoMm - 1.9);
        CerrarCara(estado);
    }

    private XGraphicsState AbrirCara(double x, double y)
    {
        var estado = graficos.Save();
        graficos.TranslateTransform(x, y);
        graficos.IntersectClip(Redondeado(0, 0, AnchoMm, AltoMm, 3.18));
        return estado;
    }

    // El borde es la línea de corte.
    private void CerrarCara(XGraphicsState estado)
    {
        graficos.DrawPath(new XPen(XColor.FromArgb(0xBC, 0xC7, 0xD4), 1), Redondeado(0, 0, AnchoMm, AltoMm, 3.18));
        graficos.Restore(estado);
    }

    private void Emisor(double izquierda, double arriba, double derecha, XBrush color, bool conBorde)
    {
        const double lado = 12;
        var caja = Redondeado(izquierda, arriba, lado, lado, 1.6);
        graficos.DrawPath(XBrushes.White, caja);
        if (conBorde)
            graficos.DrawPath(new XPen(Borde, 0.75), caja);
        Centrado(Iniciales(carne.ClienteNombre), Fuente(5, true), izquierda, arriba, lado, lado);

        var sitio = centros.Count == 1 ? centros[0].Nombre : textos.VariosCentros(centros.Count);
        var xTexto = izquierda + lado + 2.2;
        var ancho = AnchoMm - xTexto - derecha;
        var nombre = Medir(carne.ClienteNombre, 3.7, true, ancho, 3, altoMaximo: 9);
        var detalle = Medir(sitio, 2.5, false, ancho, 1);
        var yNombre = arriba + ((lado - nombre.Alto - detalle.Alto) / 2);
        Escribir(nombre, true, color, xTexto, yNombre);
        Escribir(detalle, false, color, xTexto, yNombre + nombre.Alto);
    }

    // El sitio de la foto. El Trabajador no tiene foto en TALVEG: van sus iniciales.
    private void Retrato()
    {
        const double x = 3, y = 16.4, ancho = 18.5, alto = 22.8;
        graficos.DrawPath(new XSolidBrush(Claro), Redondeado(x, y, ancho, alto, 1.8));
        Centrado(Iniciales(carne.TrabajadorNombre), Fuente(9, true), x, y, ancho, alto);
    }

    // Solo si todos los Centros comparten fecha: con fechas distintas, cada Centro lleva la suya detrás.
    private void FechaDeAcceso()
    {
        var fechas = centros.Select(c => c.ValidoHastaQr).Distinct().ToArray();
        if (fechas is not [{ } fecha])
            return;

        var texto = PresentacionTenantTec.Fecha(fecha);
        var (rotulo, dato) = (Fuente(2.5, true), Fuente(3.7, true));
        var largo = Math.Max(EnMm(graficos.MeasureString(textos.AccesoHasta, rotulo).Width), EnMm(graficos.MeasureString(texto, dato).Width));
        const double izquierda = 1.4, ancho = 8.4, abajo = AltoMm - 2.8;
        graficos.DrawPath(_color, Redondeado(izquierda, abajo - largo - 2.8, ancho, largo + 2.8, 1));

        // Girado 90 grados: se lee de abajo arriba, junto al borde izquierdo.
        var estado = graficos.Save();
        graficos.TranslateTransform(Pt(izquierda), Pt(abajo - 1.4));
        graficos.RotateTransform(-90);
        Texto(textos.AccesoHasta, rotulo, XBrushes.White, 0, 2.9);
        Texto(texto, dato, XBrushes.White, 0, 7.2);
        graficos.Restore(estado);
    }

    // Curvas de nivel que se cierran hacia un cauce, en blanco translúcido sobre el color.
    private void Franja(double arriba, double alto, double desde)
    {
        graficos.DrawRectangle(_color, 0, Pt(arriba), Ancho, Pt(alto));
        var estado = graficos.Save();
        graficos.IntersectClip(new XRect(0, Pt(arriba + (alto * desde)), Ancho, Pt(alto * (1 - desde))));
        var trazo = new XPen(XColor.FromArgb(87, 255, 255, 255), Pt(0.35));
        const int curvas = 17;
        for (var k = 0; k < curvas; k++)
        {
            var t = (k / (double)(curvas - 1) * 2) - 1;
            var separacion = Math.CopySign(Math.Pow(Math.Abs(t), 1.35), t);
            var puntos = Enumerable.Range(0, 25).Select(i =>
            {
                var x = i / 24d;
                var cauce = 0.56 + (0.17 * Math.Sin((x * 5.1) + 0.4)) - (0.22 * (x - 0.5));
                var y = cauce + (separacion * (0.78 + (0.20 * Math.Sin((x * 4.2) + 1.7))))
                    + (0.056 * Math.Sin((x * 11) + (k * 0.55)) * Math.Abs(separacion));
                return new XPoint(x * Ancho, Pt(arriba + (y * alto)));
            }).ToArray();
            graficos.DrawCurve(trazo, puntos);
        }

        graficos.Restore(estado);
    }

    // El QR va en vectores, un rectángulo por cada tramo de módulos negros de una fila: nítido al imprimir y sin pasar por
    // ningún decodificador de imagen (el PNG paletizado de QRCoder no lo lee PDFsharp). La matriz ya trae la zona de
    // silencio. Corrección M: el token cabe de sobra y el QR resiste algo de desgaste del papel.
    private void Codigo(string token)
    {
        using var generador = new QRCodeGenerator();
        using var datos = generador.CreateQrCode(token, QRCodeGenerator.ECCLevel.M);
        var matriz = datos.ModuleMatrix;
        var ladoMm = LadoDelQrMm(matriz.Count);
        var (x, y) = (Pt(AnchoMm - 2.8 - ladoMm), Pt(AltoMm - 2.8 - ladoMm));
        graficos.DrawPath(XBrushes.White, Redondeado(AnchoMm - 2.8 - ladoMm, AltoMm - 2.8 - ladoMm, ladoMm, ladoMm, 1.6));
        var lado = Pt(ladoMm) / matriz.Count;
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

    private sealed record Bloque(IReadOnlyList<string> Lineas, double Letra)
    {
        public double Alto => Lineas.Count * Letra * 1.15;
    }

    /// <summary>Reduce la letra hasta que el texto quepa sin partir palabras; en el mínimo, corta con puntos suspensivos.</summary>
    private Bloque Medir(string texto, double letra, bool negrita, double ancho, int maximoLineas, double altoMaximo = double.MaxValue)
    {
        for (var actual = letra; ; actual = Math.Max(TextoMinimoMm, actual - 0.2))
        {
            var fuente = Fuente(actual, negrita);
            var bloque = new Bloque(GeneradorPdfCarne.Ajustar(graficos, texto, fuente, Pt(ancho)), actual);
            var palabrasEnteras = texto.Split(' ', StringSplitOptions.RemoveEmptyEntries).All(p => graficos.MeasureString(p, fuente).Width <= Pt(ancho));
            if (palabrasEnteras && bloque.Lineas.Count <= maximoLineas && bloque.Alto <= altoMaximo)
                return bloque;
            if (actual > TextoMinimoMm)
                continue;
            if (bloque.Lineas.Count <= maximoLineas)
                return bloque;

            var ultima = bloque.Lineas[maximoLineas - 1];
            while (ultima.Length > 1 && graficos.MeasureString(ultima + "…", fuente).Width > Pt(ancho))
                ultima = ultima[..^1];
            return new Bloque([.. bloque.Lineas.Take(maximoLineas - 1), ultima + "…"], actual);
        }
    }

    private void Escribir(Bloque bloque, bool negrita, XBrush color, double x, double y)
    {
        var fuente = Fuente(bloque.Letra, negrita);
        for (var i = 0; i < bloque.Lineas.Count; i++)
            Texto(bloque.Lineas[i], fuente, color, x, y + (i * bloque.Letra * 1.15) + (bloque.Letra * 0.95));
    }

    private double Parrafo(string texto, double letra, bool negrita, XBrush color, double x, double y, double ancho, int maximoLineas)
    {
        var bloque = Medir(texto, letra, negrita, ancho, maximoLineas);
        Escribir(bloque, negrita, color, x, y);
        return y + bloque.Alto;
    }

    private void Texto(string texto, XFont fuente, XBrush color, double x, double lineaBase) =>
        graficos.DrawString(texto, fuente, color, new XPoint(Pt(x), Pt(lineaBase)));

    private void Centrado(string texto, XFont fuente, double x, double y, double ancho, double alto) =>
        graficos.DrawString(texto, fuente, _color, new XRect(Pt(x), Pt(y), Pt(ancho), Pt(alto)), XStringFormats.Center);

    private static string Iniciales(string nombre) => string.Concat(
        nombre.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(p => char.IsLetterOrDigit(p[0])).Take(2)
            .Select(p => char.ToUpper(p[0], CultureInfo.InvariantCulture)));

    private static XFont Fuente(double mm, bool negrita) =>
        new(EmbeddedFontResolver.NombreFuente, Pt(mm), negrita ? XFontStyleEx.Bold : XFontStyleEx.Regular);

    private static XGraphicsPath Redondeado(double x, double y, double ancho, double alto, double radio)
    {
        var trazado = new XGraphicsPath();
        trazado.AddRoundedRectangle(Pt(x), Pt(y), Pt(ancho), Pt(alto), Pt(2 * radio), Pt(2 * radio));
        return trazado;
    }

    private static double Pt(double mm) => mm * PuntosPorMm;

    private static double EnMm(double puntos) => puntos / PuntosPorMm;
}
