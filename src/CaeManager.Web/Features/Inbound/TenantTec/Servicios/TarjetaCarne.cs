using System.Globalization;
using CaeManager.Application.Inbound.CredencialesAcceso.Queries.ObtenerCarnesTec;
using CaeManager.Web.Reportes;
using PdfSharp.Drawing;
using QRCoder;

namespace CaeManager.Web.Features.Inbound.TenantTec.Servicios;

/// <summary>
/// Las dos caras de la tarjeta del carné, modelo «Todo delante»: cara, datos y QR en la misma cara, y los Centros detrás. Tarjeta
/// CR80 vertical a tamaño real, con todas las medidas en milímetros. No imprime ningún estado: el papel no puede saber si la
/// credencial sigue vigente, y lo dice el pie. Ningún nombre se corta: uno largo baja de letra hasta el mínimo del diseño y
/// ocupa más líneas. Los únicos rectángulos del PDF son los módulos del QR; el resto se dibuja con trazados, para que un lector
/// del PDF pueda reconstruir el código.
/// </summary>
public sealed class TarjetaCarne(
    XGraphics graficos, CarneTecDto carne, IReadOnlyList<CentroCarneTecDto> centros, TextosTarjetaCarne textos)
{
    /// <summary>Lado del QR con su zona de silencio, igual con uno, dos o tres Centros.</summary>
    public const double LadoQrMm = 41;

    private const double AnchoMm = 53.98;
    private const double AltoMm = 85.6;
    private const double PuntosPorMm = 72 / 25.4;
    private const double TextoMinimoMm = 2.5;
    private const double IzquierdaDatosMm = 23.4;
    private const double AnchoDatosMm = AnchoMm - IzquierdaDatosMm - 1.6;

    public const double Ancho = AnchoMm * PuntosPorMm;
    public const double Alto = AltoMm * PuntosPorMm;

    private static readonly XColor Fuerte = XColor.FromArgb(0x1C, 0x2F, 0x7C);
    private static readonly XColor Claro = XColor.FromArgb(0xDD, 0xE5, 0xFF);
    private static readonly XBrush Tinta = new XSolidBrush(XColor.FromArgb(0x16, 0x1E, 0x27));
    private static readonly XBrush Gris = new XSolidBrush(XColor.FromArgb(0x46, 0x56, 0x6C));
    private static readonly XColor Borde = XColor.FromArgb(0xCB, 0xD5, 0xE1);

    private readonly XBrush _color = new XSolidBrush(Fuerte);

    // Único sitio que lo decide: si la Empresa no cabe en una línea delante, va detrás, entera.
    private readonly bool _empresaDetras =
        graficos.MeasureString(carne.EmpresaNombre, Fuente(TextoMinimoMm, false)).Width > Pt(AnchoDatosMm);

    public void DibujarDelante(double x, double y, string token)
    {
        var estado = AbrirCara(x, y);
        Emisor(3, 2.6, 2.5, _color, conBorde: true);
        Retrato();

        const double separacion = 0.6;
        var hayDocumento = !string.IsNullOrEmpty(carne.DocumentoParcial);
        var partes = new List<(string Texto, double Letra, bool Negrita)> { (carne.TrabajadorNombre, carne.TrabajadorNombre.Length > 22 ? 2.6 : 4.2, true) };
        if (!string.IsNullOrWhiteSpace(carne.Puesto))
            partes.Add((carne.Puesto, 2.6, true));
        if (carne.EmpresaNombre.Length > 0 && !_empresaDetras)
            partes.Add((carne.EmpresaNombre, 2.5, false));
        var bloques = Encajar(AnchoDatosMm, (hayDocumento ? 20.8 : 24.8) - separacion, [.. partes]);
        var yDatos = 15.4;
        for (var i = 0; i < bloques.Count; i++)
        {
            Escribir(bloques[i], i == 0 ? Tinta : bloques[i].Negrita ? _color : Gris, IzquierdaDatosMm, yDatos);
            yDatos += bloques[i].Alto + (i == 0 ? separacion : 0);
        }

        if (hayDocumento)
        {
            var rotulo = Fuente(2.5, false);
            Texto(textos.Documento, rotulo, Gris, IzquierdaDatosMm, 39.6);
            Texto(carne.DocumentoParcial!.Replace("****", "···· "), Fuente(3.3, true), Tinta,
                IzquierdaDatosMm + EnMm(graficos.MeasureString(textos.Documento, rotulo).Width) + 1, 39.6);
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
        Franja(0, _empresaDetras ? 23 : 28, desde: 0.5);
        Emisor(4, 4, 3, XBrushes.White, conBorde: false);

        var pie = Encajar(ancho, 14.6, (textos.Pie, 2.5, false))[0];
        var documento = Encajar(ancho, 6, (textos.LlevaDocumento, 2.5, false))[0];
        var yPie = pieInferior - pie.Alto;
        var yDocumento = yPie - documento.Alto - 1.2;

        var yCentros = _empresaDetras ? 24.6 : 31;
        if (_empresaDetras)
        {
            var empresa = Encajar(ancho, 12, (textos.EmpresaContratista, 2.7, true), (carne.EmpresaNombre, 2.5, false));
            Escribir(empresa[0], _color, izquierda, yCentros);
            Escribir(empresa[1], Tinta, izquierda, yCentros + empresa[0].Alto);
            yCentros += empresa.Sum(b => b.Alto) + 1.2;
        }

        var titulo = Encajar(ancho, 3.4, (textos.CentrosYFin, 2.7, true))[0];
        Escribir(titulo, _color, izquierda, yCentros);
        yCentros += titulo.Alto + 0.4;
        const double margenFila = 1.4;
        var porFecha = centros.OrderBy(c => c.ValidoHastaQr ?? DateOnly.MaxValue).ThenBy(c => c.Nombre, StringComparer.CurrentCulture).ToArray();
        var fechas = porFecha.Select(c => c.ValidoHastaQr is { } hasta ? PresentacionTenantTec.Fecha(hasta) : string.Empty).ToArray();
        var fuenteFecha = Fuente(2.5, false);
        var anchoFecha = fechas.Max(f => EnMm(graficos.MeasureString(f, fuenteFecha).Width));
        var nombres = Encajar(ancho - anchoFecha - 2, yDocumento - 1 - yCentros - (margenFila * porFecha.Length),
            [.. porFecha.Select(c => (c.Nombre, 2.5, false))]);
        for (var i = 0; i < porFecha.Length; i++)
        {
            Escribir(nombres[i], Tinta, izquierda, yCentros + 0.6);
            Texto(fechas[i], fuenteFecha, Tinta, AnchoMm - izquierda - EnMm(graficos.MeasureString(fechas[i], fuenteFecha).Width), yCentros + 0.6 + (2.5 * 0.95));
            yCentros += nombres[i].Alto + margenFila;
            graficos.DrawLine(new XPen(Borde, 0.5), Pt(izquierda), Pt(yCentros), Pt(AnchoMm - izquierda), Pt(yCentros));
        }

        Escribir(documento, Gris, izquierda, yDocumento);
        Escribir(pie, Gris, izquierda, yPie);

        Banda(AltoMm - 5.6, 5.6);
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
        // Con la letra mínima el texto puede pasar de la caja del logotipo, sin llegar a los datos de la persona.
        const double holgura = 2.4;
        var bloques = Encajar(ancho, lado, holgura, (carne.ClienteNombre, 3.7, true), (sitio, 2.5, false));
        var altoTexto = bloques.Sum(b => b.Alto);
        var yNombre = Math.Min(arriba + ((lado - altoTexto) / 2), arriba + lado + 0.6 - altoTexto);
        Escribir(bloques[0], color, xTexto, yNombre);
        Escribir(bloques[1], color, xTexto, yNombre + bloques[0].Alto);
    }

    // El sitio de la foto. El Trabajador no tiene foto en TALVEG: van sus iniciales.
    private void Retrato()
    {
        const double x = 3, y = 16.4, ancho = 18.5, alto = 22.8;
        graficos.DrawPath(new XSolidBrush(Claro), Redondeado(x, y, ancho, alto, 1.8));
        Centrado(Iniciales(carne.TrabajadorNombre), Fuente(9, true), x, y, ancho, alto);
    }

    // La primera que vence de las que firma este código: con otra, la tarjeta prometería días que algún Centro no da.
    private void FechaDeAcceso()
    {
        if (centros.Min(c => c.ValidoHastaQr) is not { } fecha)
            return;

        var texto = PresentacionTenantTec.Fecha(fecha);
        var (rotulo, dato) = (Fuente(2.5, true), Fuente(3.7, true));
        var largo = Math.Max(EnMm(graficos.MeasureString(textos.AccesoHasta, rotulo).Width), EnMm(graficos.MeasureString(texto, dato).Width));
        const double izquierda = 1.2, ancho = 8.4, abajo = AltoMm - 1.8;
        graficos.DrawPath(_color, Redondeado(izquierda, abajo - largo - 2.8, ancho, largo + 2.8, 1));

        // Girado 90 grados: se lee de abajo arriba, junto al borde izquierdo.
        var estado = graficos.Save();
        graficos.TranslateTransform(Pt(izquierda), Pt(abajo - 1.4));
        graficos.RotateTransform(-90);
        Texto(textos.AccesoHasta, rotulo, XBrushes.White, 0, 2.9);
        Texto(texto, dato, XBrushes.White, 0, 7.2);
        graficos.Restore(estado);
    }

    private void Banda(double arriba, double alto) => graficos.DrawPath(_color, TrazadoDeBanda(arriba, alto));

    private static XGraphicsPath TrazadoDeBanda(double arriba, double alto)
    {
        var trazado = new XGraphicsPath();
        trazado.AddPolygon([new(0, Pt(arriba)), new(Ancho, Pt(arriba)), new(Ancho, Pt(arriba + alto)), new(0, Pt(arriba + alto))]);
        return trazado;
    }

    // Curvas de nivel que se cierran hacia un cauce, en blanco translúcido sobre el color.
    private void Franja(double arriba, double alto, double desde)
    {
        Banda(arriba, alto);
        var estado = graficos.Save();
        graficos.IntersectClip(TrazadoDeBanda(arriba + (alto * desde), alto * (1 - desde)));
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
        const double izquierda = AnchoMm - 1.8 - LadoQrMm, arriba = AltoMm - 1.8 - LadoQrMm;
        var (x, y) = (Pt(izquierda), Pt(arriba));
        graficos.DrawPath(XBrushes.White, Redondeado(izquierda, arriba, LadoQrMm, LadoQrMm, 1.6));
        var lado = Pt(LadoQrMm) / matriz.Count;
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

    private sealed record Bloque(IReadOnlyList<string> Lineas, double Letra, bool Negrita)
    {
        public double Alto => Lineas.Count * Letra * 1.15;
    }

    /// <summary>
    /// Reparte los textos en líneas y baja la letra de todos hasta que quepan juntos en el alto, sin pasar de
    /// <see cref="TextoMinimoMm"/>. Solo parte una palabra si ni con esa letra cabe en una línea. Si no caben, no hay tarjeta:
    /// nunca sale un nombre cortado ni ilegible.
    /// </summary>
    private IReadOnlyList<Bloque> Encajar(double ancho, double alto, params (string Texto, double Letra, bool Negrita)[] partes) =>
        Encajar(ancho, alto, 0, partes);

    private IReadOnlyList<Bloque> Encajar(
        double ancho, double alto, double holguraConLetraMinima, params (string Texto, double Letra, bool Negrita)[] partes)
    {
        const double paso = 0.1;
        var margen = partes.Max(p => p.Letra) - TextoMinimoMm;
        for (var reduccion = 0d; ; reduccion += paso)
        {
            var enElMinimo = reduccion >= margen;
            var palabrasEnteras = true;
            var bloques = new List<Bloque>();
            foreach (var (texto, preferida, negrita) in partes)
            {
                var letra = Math.Max(TextoMinimoMm, preferida - reduccion);
                var fuente = Fuente(letra, negrita);
                palabrasEnteras &= texto.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                    .All(p => graficos.MeasureString(p, fuente).Width <= Pt(ancho));
                bloques.Add(new(GeneradorPdfCarne.Ajustar(graficos, texto, fuente, Pt(ancho)), letra, negrita));
            }

            if ((palabrasEnteras || enElMinimo) && bloques.Sum(b => b.Alto) <= alto + (enElMinimo ? holguraConLetraMinima : 0))
                return bloques;
            if (enElMinimo)
                throw new TextoNoCabeEnElCarneException();
        }
    }

    private void Escribir(Bloque bloque, XBrush color, double x, double y)
    {
        var fuente = Fuente(bloque.Letra, bloque.Negrita);
        for (var i = 0; i < bloque.Lineas.Count; i++)
            Texto(bloque.Lineas[i], fuente, color, x, y + (i * bloque.Letra * 1.15) + (bloque.Letra * 0.95));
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
