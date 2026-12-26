using System.Globalization;
using CaeManager.Web.Reportes;
using PdfSharp.Drawing;
using PdfSharp.Pdf;

namespace CaeManager.Web.Exportacion;

/// <summary>
/// El PDF de un listado: título y subtítulo en la primera página, una tabla de columnas fijas cuya cabecera se repite en
/// cada página nueva y, si las hay, líneas de pie en gris bajo la tabla. Es el único dibujo de tabla en PDF: lo usan los
/// informes de Reportes (<c>GeneradorPdfInforme</c>) y el resumen de permanencia (<c>GeneradorPdfResumenPermanencia</c>).
/// Vive en el Núcleo porque Inbound -> Outbound es una lista cerrada (ADR-013 § 4.3) y Reportes es Outbound; de Reportes
/// solo lee la constante del nombre de la fuente, que el compilador inserta en el sitio de uso y no crea dependencia. La
/// fuente embebida la registra Program.cs.
/// </summary>
public static class PdfDeListado
{
    private const double Margen = 40;
    private const double AltoFila = 20;
    private const double Interlineado = 12;

    public static byte[] Generar(
        string titulo, string subtitulo, string[] cabeceras, double[] anchoColumnas, IReadOnlyList<string[]> filas,
        IEnumerable<string>? lineasPie = null) =>
        Generar(titulo, subtitulo, cabeceras, anchoColumnas, filas, lineasPie, ajustarPrimeraColumnaYPie: false);

    internal static byte[] Generar(
        string titulo, string subtitulo, string[] cabeceras, double[] anchoColumnas, IReadOnlyList<string[]> filas,
        IEnumerable<string>? lineasPie, bool ajustarPrimeraColumnaYPie, bool ajustarTabla = false)
    {
        using var documento = new PdfDocument();
        var fuenteTitulo = new XFont(EmbeddedFontResolver.NombreFuente, 16, XFontStyleEx.Bold);
        var fuenteSubtitulo = new XFont(EmbeddedFontResolver.NombreFuente, 9, XFontStyleEx.Regular);
        var fuenteCabecera = new XFont(EmbeddedFontResolver.NombreFuente, 9, XFontStyleEx.Bold);
        var fuenteCelda = new XFont(EmbeddedFontResolver.NombreFuente, 9, XFontStyleEx.Regular);

        PdfPage? pagina = null;
        XGraphics? graficos = null;
        double y = 0;

        // En los informes cada celda conserva el texto completo. En permanencia se abrevia solo el nombre,
        // que es la primera línea de su celda; lo que lo distingue de otro igual va debajo y se dibuja entero.
        string[][] PrepararFila(string[] celdas, XFont fuente, bool recortarNombre = false)
        {
            double Medir(string texto) => graficos!.MeasureString(texto, fuente).Width;
            var lineas = new string[celdas.Length][];
            for (var i = 0; i < celdas.Length; i++)
            {
                var ancho = anchoColumnas[i] - 4;
                if (ajustarTabla && Medir(celdas[i]) > ancho)
                    lineas[i] = Partir(celdas[i], ancho, Medir).ToArray();
                else if (recortarNombre && i == 0)
                {
                    var partes = celdas[i].Split('\n');
                    lineas[i] = [Recortar(partes[0], ancho, Medir), .. partes.Skip(1).SelectMany(parte => Partir(parte, ancho, Medir))];
                }
                else
                    lineas[i] = [celdas[i]];
            }
            return lineas;
        }

        void DibujarLinea(string[][] celdas, XFont fuente, int linea)
        {
            var x = Margen;
            for (var i = 0; i < celdas.Length; i++)
            {
                if (linea < celdas[i].Length)
                    graficos!.DrawString(celdas[i][linea], fuente, XBrushes.Black, new XPoint(x, y));
                x += anchoColumnas[i];
            }
        }

        static int NumeroLineas(string[][] celdas) => celdas.Select(c => c.Length).Prepend(1).Max();

        string[][]? encabezado = null;
        void NuevaPagina(bool conTitulo)
        {
            graficos?.Dispose();
            pagina = documento.AddPage();
            graficos = XGraphics.FromPdfPage(pagina);
            y = Margen;
            if (conTitulo)
            {
                graficos.DrawString(titulo, fuenteTitulo, XBrushes.Black, new XPoint(Margen, y));
                y += 22;
                var ancho = pagina.Width.Point - 2 * Margen;
                var lineas = ajustarTabla && AnchoPie(subtitulo) > ancho
                    ? Partir(subtitulo, ancho, AnchoPie)
                    : new[] { subtitulo };
                foreach (var linea in lineas)
                {
                    graficos.DrawString(linea, fuenteSubtitulo, XBrushes.Gray, new XPoint(Margen, y));
                    y += Interlineado;
                }
                y += AltoFila - Interlineado;
            }

            encabezado ??= PrepararFila(cabeceras, fuenteCabecera);
            var altoCabecera = NumeroLineas(encabezado);
            for (var i = 0; i < altoCabecera; i++)
            {
                if (i > 0) y += Interlineado;
                DibujarLinea(encabezado, fuenteCabecera, i);
            }
            y += 4;
            graficos.DrawLine(XPens.Gray, Margen, y, pagina.Width.Point - Margen, y);
            y += AltoFila - 8;
        }

        double AnchoPie(string texto) => graficos!.MeasureString(texto, fuenteSubtitulo).Width;

        NuevaPagina(conTitulo: true);
        foreach (var fila in filas)
        {
            var celdas = PrepararFila(fila, fuenteCelda, recortarNombre: ajustarPrimeraColumnaYPie);
            var lineas = NumeroLineas(celdas);
            if (y + AltoFila + (lineas - 1) * Interlineado > pagina!.Height.Point - Margen)
                NuevaPagina(conTitulo: false);

            for (var i = 0; i < lineas; i++)
            {
                // Una fila mayor que la propia página continúa bajo la cabecera de la siguiente.
                if (i > 0 && y + Interlineado + AltoFila > pagina!.Height.Point - Margen)
                    NuevaPagina(conTitulo: false);
                else if (i > 0)
                    y += Interlineado;
                DibujarLinea(celdas, fuenteCelda, i);
            }
            y += AltoFila;
        }

        y += 6;
        var pie = lineasPie ?? [];
        if (ajustarPrimeraColumnaYPie)
            pie = pie.SelectMany(nota => Partir(nota, pagina!.Width.Point - 2 * Margen, AnchoPie));

        foreach (var linea in pie)
        {
            if (y + AltoFila > pagina!.Height.Point - Margen)
                NuevaPagina(conTitulo: false);
            graficos!.DrawString(linea, fuenteSubtitulo, XBrushes.Gray, new XPoint(Margen, y));
            y += 12;
        }

        graficos?.Dispose();
        using var salida = new MemoryStream();
        documento.Save(salida);
        return salida.ToArray();
    }

    private static string Recortar(string nombre, double ancho, Func<string, double> medir)
    {
        if (medir(nombre) <= ancho)
            return nombre;
        if (medir("…") > ancho)
            return string.Empty;

        // Solo se corta entre elementos de texto, nunca dentro de un par sustituto ni antes de un acento combinado.
        var corte = 0;
        while (corte < nombre.Length)
        {
            var fin = corte + StringInfo.GetNextTextElementLength(nombre.AsSpan(corte));
            if (medir(nombre[..fin] + "…") > ancho)
                break;
            corte = fin;
        }
        return nombre[..corte] + "…";
    }

    private static IEnumerable<string> Partir(string nota, double ancho, Func<string, double> medir)
    {
        var linea = string.Empty;
        // Se parte solo por el espacio, como antes: un espacio duro (NBSP) sigue uniendo sus dos palabras.
        foreach (var palabra in nota.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var candidata = linea.Length == 0 ? palabra : linea + " " + palabra;
            if (medir(candidata) <= ancho)
            {
                linea = candidata;
                continue;
            }

            if (linea.Length > 0)
                yield return linea;
            linea = palabra;
            if (medir(linea) <= ancho)
                continue;

            // Una palabra que no cabe ni en una línea vacía continúa en la siguiente sin perder caracteres. Se parte entre
            // elementos de texto, como el recorte: nunca dentro de un par sustituto ni antes de un acento combinado.
            linea = string.Empty;
            var elementos = StringInfo.GetTextElementEnumerator(palabra);
            while (elementos.MoveNext())
            {
                var elemento = elementos.GetTextElement();
                var siguiente = linea + elemento;
                if (linea.Length > 0 && medir(siguiente) > ancho)
                {
                    yield return linea;
                    linea = elemento;
                }
                else
                    linea = siguiente;
            }
        }
        if (linea.Length > 0)
            yield return linea;
    }
}
