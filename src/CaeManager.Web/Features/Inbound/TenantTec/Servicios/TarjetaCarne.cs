using System.Globalization;
using CaeManager.Application.Inbound.CredencialesAcceso.Queries.ObtenerCarnesTec;
using CaeManager.Web.Reportes;
using PdfSharp.Drawing;
using QRCoder;

namespace CaeManager.Web.Features.Inbound.TenantTec.Servicios;

/// <summary>
/// Las dos caras de la tarjeta del carné, modelo «Todo delante»: cara, datos y QR en la misma cara, y los Centros detrás. Tarjeta
/// CR80 vertical a tamaño real, con todas las medidas en milímetros. No imprime ningún estado: el papel no puede saber si la
/// credencial sigue vigente, y lo dice el pie. Un texto largo baja de letra hasta el mínimo del diseño y ocupa más líneas. Si ni
/// así cabe, se corta con puntos suspensivos y la hoja lo lleva completo junto a la tarjeta. El nombre de la persona y la fecha
/// nunca se cortan: un nombre muy largo se lleva el sitio de la Empresa contratista, que pasa detrás, y el del puesto, y baja
/// de ese mínimo. Los únicos rectángulos del PDF son los módulos del QR; el resto se dibuja con trazados, para que un lector del
/// PDF pueda reconstruir el código.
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
    // Hasta aquí baja el nombre de la persona sin quitar el puesto de la tarjeta.
    private const double NombreMinimoConPuestoMm = 2;
    // Tope de protección. Con el máximo del dominio (100 + 150 caracteres) el nombre cabe antes de llegar a él, también con las
    // letras más anchas de la fuente y las líneas a medio llenar.
    private const double NombreMinimoMm = 0.5;
    private const double Interlineado = 1.15;
    private const double SeparacionNombreMm = 0.6;
    private const double IzquierdaDatosMm = 23.4;
    private const double AnchoDatosMm = AnchoMm - IzquierdaDatosMm - 1.6;
    private const double IzquierdaDetrasMm = 4;
    private const double MargenFilaMm = 1.4;

    public const double Ancho = AnchoMm * PuntosPorMm;
    public const double Alto = AltoMm * PuntosPorMm;

    private static readonly XBrush Tinta = new XSolidBrush(XColor.FromArgb(0x16, 0x1E, 0x27));
    private static readonly XBrush Gris = new XSolidBrush(XColor.FromArgb(0x46, 0x56, 0x6C));
    private static readonly XColor Borde = XColor.FromArgb(0xCB, 0xD5, 0xE1);

    private readonly XBrush _color = Pincel(TonosCarne.De(carne.Color).Fuerte);
    private readonly XBrush _claro = Pincel(TonosCarne.De(carne.Color).Claro);

    private DatosDelante? _datos;

    private DatosDelante Datos => _datos ??= MedirDelante();

    public void DibujarDelante(double x, double y, string token)
    {
        var estado = AbrirCara(x, y);
        Emisor(3, 2.6, 2.5, _color, conBorde: true);
        Retrato();

        var bloques = Datos.Bloques;
        var yDatos = 15.4;
        for (var i = 0; i < bloques.Count; i++)
        {
            Escribir(bloques[i], i == 0 ? Tinta : bloques[i].Negrita ? _color : Gris, IzquierdaDatosMm, yDatos);
            yDatos += bloques[i].Alto + (i == 0 ? SeparacionNombreMm : 0);
        }

        const double altoFranja = 44.6;
        Franja(AltoMm - altoFranja, altoFranja, desde: 0);
        Codigo(token);
        FechaDeAcceso();
        CerrarCara(estado);
    }

    private sealed record DatosDelante(IReadOnlyList<Bloque> Bloques, bool EmpresaDetras);

    // Único sitio que decide qué datos de la persona van delante. El nombre va siempre entero y los demás ceden por orden: antes
    // de encogerlo se recorta el puesto y la Empresa pasa detrás; con uno largo, el puesto se queda en una línea y el nombre baja
    // de letra; por debajo de 2 mm, solo cuando el puesto ya ha salido de la tarjeta.
    private DatosDelante MedirDelante()
    {
        var normal = LetraSinPartirPalabras(carne.TrabajadorNombre, carne.TrabajadorNombre.Length > 22 ? 2.6 : 4.2);
        var empresa = carne.EmpresaNombre.Length > 0
            && graficos.MeasureString(carne.EmpresaNombre, Fuente(TextoMinimoMm, false)).Width <= Pt(AnchoDatosMm)
                ? new Bloque([carne.EmpresaNombre], TextoMinimoMm, false)
                : null;
        return Colocar(normal, normal, Puesto(int.MaxValue), empresa)
            ?? Colocar(normal, normal, Puesto(2), empresa)
            ?? Colocar(normal, TextoMinimoMm, Puesto(2), null)
            ?? Colocar(TextoMinimoMm, NombreMinimoConPuestoMm, Puesto(1), null)
            ?? Colocar(TextoMinimoMm, NombreMinimoMm, null, null)
            ?? throw new NombreNoCabeEnElCarneException();
    }

    // Con la mayor letra del nombre, entre las dos, con la que todo cabe. Nulo si no cabe con ninguna.
    private DatosDelante? Colocar(double desde, double hasta, Bloque? puesto, Bloque? empresa)
    {
        const double alto = 24.8 - SeparacionNombreMm;
        Bloque[] resto = [.. new[] { puesto, empresa }.OfType<Bloque>()];
        foreach (var letra in Letras(desde, hasta))
        {
            var nombre = EnLineas(carne.TrabajadorNombre, letra);
            if (nombre.Alto + resto.Sum(b => b.Alto) <= alto)
                return new([nombre, .. resto], EmpresaDetras: empresa is null && carne.EmpresaNombre.Length > 0);
        }

        return null;
    }

    private Bloque? Puesto(int maximoDeLineas)
    {
        if (string.IsNullOrWhiteSpace(carne.Puesto))
            return null;

        var bloque = EnLineas(carne.Puesto, LetraSinPartirPalabras(carne.Puesto, 2.6));
        if (bloque.Lineas.Count > maximoDeLineas)
            bloque = EnLineas(carne.Puesto, TextoMinimoMm);
        if (bloque.Lineas.Count <= maximoDeLineas)
            return bloque;
        bloque = bloque with { Lineas = [.. bloque.Lineas.Take(maximoDeLineas)], Recortado = true };
        return bloque with { Lineas = [.. bloque.Lineas.SkipLast(1), ConPuntos(bloque, AnchoDatosMm)] };
    }

    private Bloque EnLineas(string texto, double letra) =>
        new(GeneradorPdfCarne.Ajustar(graficos, texto, Fuente(letra, true), Pt(AnchoDatosMm)), letra, true);

    // La mayor letra, sin bajar del mínimo del diseño, con la que cada palabra cabe en una línea.
    private double LetraSinPartirPalabras(string texto, double preferida)
    {
        var palabras = texto.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return Letras(preferida, TextoMinimoMm)
            .Where(letra => palabras.All(p => graficos.MeasureString(p, Fuente(letra, true)).Width <= Pt(AnchoDatosMm)))
            .DefaultIfEmpty(TextoMinimoMm).First();
    }

    // De mayor a menor, de 0,05 en 0,05 mm y con las dos incluidas.
    private static IEnumerable<double> Letras(double desde, double hasta)
    {
        const int pasosPorMm = 20;
        for (var pasos = (int)Math.Round(desde * pasosPorMm); pasos >= (int)Math.Round(hasta * pasosPorMm); pasos--)
            yield return pasos / (double)pasosPorMm;
    }

    /// <summary>Si los nombres de todos los Centros caben enteros detrás. Con uno solo siempre se imprime la tarjeta.</summary>
    public bool CabenLosCentros =>
        centros.Count == 1 || (MedirDetras().Nombres is { Cabe: true } nombres && !nombres.Bloques.Any(b => b.Recortado));

    public void DibujarDetras(double x, double y)
    {
        var estado = AbrirCara(x, y);
        Franja(0, Datos.EmpresaDetras ? 23 : 28, desde: 0.5);
        Emisor(4, 4, 3, XBrushes.White, conBorde: false);

        var detras = MedirDetras();
        if (detras.Empresa is [var rotulo, var empresa])
        {
            Escribir(rotulo, _color, IzquierdaDetrasMm, ArribaDetrasMm);
            Escribir(empresa, Tinta, IzquierdaDetrasMm, ArribaDetrasMm + rotulo.Alto);
        }

        Escribir(detras.Titulo, _color, IzquierdaDetrasMm, detras.YTitulo);
        var yCentros = detras.YCentros;
        var fuenteFecha = Fuente(2.5, false);
        var nombres = Exigir(detras.Nombres);
        for (var i = 0; i < nombres.Count; i++)
        {
            var fecha = detras.Fechas[i];
            Escribir(nombres[i], Tinta, IzquierdaDetrasMm, yCentros + 0.6);
            Texto(fecha, fuenteFecha, Tinta, AnchoMm - IzquierdaDetrasMm - EnMm(graficos.MeasureString(fecha, fuenteFecha).Width), yCentros + 0.6 + (2.5 * 0.95));
            yCentros += nombres[i].Alto + MargenFilaMm;
            graficos.DrawLine(new XPen(Borde, 0.5), Pt(IzquierdaDetrasMm), Pt(yCentros), Pt(AnchoMm - IzquierdaDetrasMm), Pt(yCentros));
        }

        Escribir(detras.Documento, Gris, IzquierdaDetrasMm, detras.YDocumento);
        Escribir(detras.Pie, Gris, IzquierdaDetrasMm, detras.YPie);

        Banda(AltoMm - 5.6, 5.6);
        var tira = Fuente(2.5, true);
        Texto(textos.Nombre, tira, XBrushes.White, (AnchoMm - EnMm(graficos.MeasureString(textos.Nombre, tira).Width)) / 2, AltoMm - 1.9);
        CerrarCara(estado);
    }

    private sealed record CaraDetras(
        IReadOnlyList<Bloque> Empresa, Bloque Titulo, double YTitulo, Reparto Nombres, IReadOnlyList<string> Fechas, double YCentros,
        Bloque Documento, double YDocumento, Bloque Pie, double YPie);

    // Lo que ocupa la cara de detrás, sin dibujar: decide si los Centros caben en una tarjeta.
    private CaraDetras MedirDetras()
    {
        const double ancho = AnchoMm - (2 * IzquierdaDetrasMm);
        const double pieInferior = 78.2;
        var pie = Encajar(ancho, 14.6, new Parte(textos.Pie, 2.5, false))[0];
        var documento = Encajar(ancho, 6, new Parte(textos.LlevaDocumento, 2.5, false))[0];
        var yPie = pieInferior - pie.Alto;
        var yDocumento = yPie - documento.Alto - 1.2;

        IReadOnlyList<Bloque> empresa = Datos.EmpresaDetras
            ? Encajar(ancho, 12, new Parte(textos.EmpresaContratista, 2.7, true), new Parte(carne.EmpresaNombre, 2.5, false, Recortable: true))
            : [];
        var yTitulo = ArribaDetrasMm + (Datos.EmpresaDetras ? empresa.Sum(b => b.Alto) + 1.2 : 0);
        var titulo = Encajar(ancho, 3.4, new Parte(textos.CentrosYFin, 2.7, true))[0];
        var yCentros = yTitulo + titulo.Alto + 0.4;

        var porFecha = centros.OrderBy(c => c.ValidoHastaQr ?? DateOnly.MaxValue).ThenBy(c => c.Nombre, StringComparer.CurrentCulture).ToArray();
        var fechas = porFecha.Select(c => c.ValidoHastaQr is { } hasta ? PresentacionTenantTec.Fecha(hasta) : string.Empty).ToArray();
        var fuenteFecha = Fuente(2.5, false);
        var anchoFecha = fechas.Max(f => EnMm(graficos.MeasureString(f, fuenteFecha).Width));
        var nombres = Repartir(ancho - anchoFecha - 2, yDocumento - 1 - yCentros - (MargenFilaMm * porFecha.Length), 0,
            [.. porFecha.Select(c => new Parte(c.Nombre, 2.5, false, Recortable: true))]);
        return new(empresa, titulo, yTitulo, nombres, fechas, yCentros, documento, yDocumento, pie, yPie);
    }

    private double ArribaDetrasMm => Datos.EmpresaDetras ? 24.6 : 31;

    private static XSolidBrush Pincel(string hex) => new(XColor.FromArgb(
        Convert.ToInt32(hex[1..3], 16), Convert.ToInt32(hex[3..5], 16), Convert.ToInt32(hex[5..7], 16)));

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
        var bloques = Encajar(ancho, lado, holgura,
            new Parte(carne.ClienteNombre, 3.7, true, Recortable: true), new Parte(sitio, 2.5, false, Recortable: true));
        var altoTexto = bloques.Sum(b => b.Alto);
        var yNombre = Math.Min(arriba + ((lado - altoTexto) / 2), arriba + lado + 0.6 - altoTexto);
        Escribir(bloques[0], color, xTexto, yNombre);
        Escribir(bloques[1], color, xTexto, yNombre + bloques[0].Alto);
    }

    // El sitio de la foto. El Trabajador no tiene foto en TALVEG: van sus iniciales.
    private void Retrato()
    {
        const double x = 3, y = 16.4, ancho = 18.5, alto = 22.8;
        graficos.DrawPath(_claro, Redondeado(x, y, ancho, alto, 1.8));
        Centrado(Iniciales(carne.TrabajadorNombre), Fuente(9, true), x, y, ancho, alto);
    }

    // La primera que vence de los Centros de esta tarjeta: con otra, prometería días que alguno de ellos no da.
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

    /// <summary>Un texto de la tarjeta con su letra preferida en milímetros.</summary>
    private readonly record struct Parte(string Texto, double Letra, bool Negrita, bool Recortable = false);

    private sealed record Bloque(IReadOnlyList<string> Lineas, double Letra, bool Negrita, bool Recortado = false)
    {
        public double Alto => Lineas.Count * Letra * Interlineado;
    }

    private sealed record Reparto(IReadOnlyList<Bloque> Bloques, bool Cabe);

    private IReadOnlyList<Bloque> Encajar(double ancho, double alto, params Parte[] partes) => Encajar(ancho, alto, 0, partes);

    private IReadOnlyList<Bloque> Encajar(double ancho, double alto, double holguraConLetraMinima, params Parte[] partes) =>
        Exigir(Repartir(ancho, alto, holguraConLetraMinima, partes));

    private static IReadOnlyList<Bloque> Exigir(Reparto reparto) =>
        reparto.Cabe ? reparto.Bloques : throw new InvalidOperationException("carne-texto-fijo");

    /// <summary>
    /// Reparte los textos en líneas y baja la letra de todos hasta que quepan juntos en el alto, sin pasar de
    /// <see cref="TextoMinimoMm"/>. Solo parte una palabra si ni con esa letra cabe en una línea. Si con la letra mínima no
    /// caben, corta con puntos suspensivos los que lo admiten, empezando por el más largo.
    /// </summary>
    private Reparto Repartir(double ancho, double alto, double holguraConLetraMinima, Parte[] partes)
    {
        const double paso = 0.1;
        var margen = partes.Max(p => p.Letra) - TextoMinimoMm;
        for (var reduccion = 0d; ; reduccion += paso)
        {
            var enElMinimo = reduccion >= margen;
            var palabrasEnteras = true;
            var bloques = new List<Bloque>();
            foreach (var (texto, preferida, negrita, _) in partes)
            {
                var letra = Math.Max(TextoMinimoMm, preferida - reduccion);
                var fuente = Fuente(letra, negrita);
                palabrasEnteras &= texto.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                    .All(p => graficos.MeasureString(p, fuente).Width <= Pt(ancho));
                bloques.Add(new(GeneradorPdfCarne.Ajustar(graficos, texto, fuente, Pt(ancho)), letra, negrita));
            }

            if (enElMinimo)
                return Recortar(bloques, partes, ancho, alto + holguraConLetraMinima);
            if (palabrasEnteras && bloques.Sum(b => b.Alto) <= alto)
                return new(bloques, true);
        }
    }

    private Reparto Recortar(List<Bloque> bloques, Parte[] partes, double ancho, double alto)
    {
        while (bloques.Sum(b => b.Alto) > alto)
        {
            var i = Enumerable.Range(0, partes.Length).Where(n => partes[n].Recortable && bloques[n].Lineas.Count > 1)
                .OrderByDescending(n => bloques[n].Lineas.Count).Cast<int?>().FirstOrDefault();
            if (i is not { } largo)
                return new(bloques, false);
            bloques[largo] = bloques[largo] with { Lineas = [.. bloques[largo].Lineas.SkipLast(1)], Recortado = true };
        }

        for (var i = 0; i < bloques.Count; i++)
            if (bloques[i].Recortado)
                bloques[i] = bloques[i] with { Lineas = [.. bloques[i].Lineas.SkipLast(1), ConPuntos(bloques[i], ancho)] };
        return new(bloques, true);
    }

    private string ConPuntos(Bloque bloque, double ancho)
    {
        var fuente = Fuente(bloque.Letra, bloque.Negrita);
        var linea = bloque.Lineas[^1];
        while (linea.Length > 1 && graficos.MeasureString(linea + "…", fuente).Width > Pt(ancho))
            linea = linea[..^1].TrimEnd();
        return linea + "…";
    }

    private void Escribir(Bloque bloque, XBrush color, double x, double y)
    {
        var fuente = Fuente(bloque.Letra, bloque.Negrita);
        for (var i = 0; i < bloque.Lineas.Count; i++)
            Texto(bloque.Lineas[i], fuente, color, x, y + (i * bloque.Letra * Interlineado) + (bloque.Letra * 0.95));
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
