using System.IO.Compression;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using ZXing;
using ZXing.Common;

namespace CaeManager.E2ETests;

/// <summary>
/// Recupera el código que firma el QR de un carné en PDF (tarjeta 40, AF-04). El generador de producción dibuja el QR en
/// vectores, un rectángulo relleno (<c>x y ancho alto re</c>) por cada tramo de módulos negros de una fila, y el token no se
/// muestra en ninguna pantalla: el único sitio donde existe, fuera del servidor, es ese PDF. Aquí se leen los flujos del PDF
/// (comprimidos con Flate o no, con la librería base), se toma el que dibuja los rectángulos, se reconstruye la matriz de módulos
/// y se pasa por un decodificador de QR (ZXing.Net, Apache-2.0), sin un navegador ni una imagen de por medio.
///
/// <para>
/// El sentido vertical de las coordenadas depende de cómo el generador voltea la página, y un QR reflejado no se decodifica: se
/// prueban los dos sentidos y vale el que decodifica. Es un decodificador de prueba: solo conoce el carné de TALVEG.
/// </para>
/// </summary>
internal static partial class LectorQrDeCarnePdf
{
    private const int PixelesPorModulo = 8;
    private const int ModulosDeSilencio = 4;
    private const int MinimoDeRectangulos = 20;

    [GeneratedRegex(@"(-?\d+(?:\.\d+)?)\s+(-?\d+(?:\.\d+)?)\s+(-?\d+(?:\.\d+)?)\s+(-?\d+(?:\.\d+)?)\s+re\b", RegexOptions.CultureInvariant)]
    private static partial Regex Rectangulo();

    [GeneratedRegex(@"(?<!end)stream\r?\n", RegexOptions.CultureInvariant)]
    private static partial Regex InicioDeFlujo();

    private readonly record struct Rect(double X, double Y, double Ancho, double Alto);

    public static string LeerToken(byte[] pdf)
    {
        var rectangulos = RectangulosDelQr(pdf);
        var matriz = Matriz(rectangulos);
        foreach (var volteada in new[] { false, true })
        {
            var texto = Decodificar(matriz, volteada);
            if (texto is not null)
                return texto;
        }

        throw new InvalidOperationException(
            $"El QR del carné no se pudo decodificar ({rectangulos.Count} rectángulos, matriz de {matriz.GetLength(0)}x{matriz.GetLength(1)}).");
    }

    private static List<Rect> RectangulosDelQr(byte[] pdf)
    {
        // Latin-1 conserva un carácter por byte: los índices del texto son los del PDF.
        var texto = Encoding.Latin1.GetString(pdf);
        foreach (Match inicio in InicioDeFlujo().Matches(texto))
        {
            var desde = inicio.Index + inicio.Length;
            var hasta = texto.IndexOf("endstream", desde, StringComparison.Ordinal);
            if (hasta < 0)
                continue;

            var contenido = Descomprimir(pdf.AsSpan(desde, hasta - desde).ToArray());
            var rectangulos = Rectangulo().Matches(Encoding.Latin1.GetString(contenido))
                .Select(m => Normalizado(
                    Numero(m.Groups[1]), Numero(m.Groups[2]), Numero(m.Groups[3]), Numero(m.Groups[4])))
                .ToList();
            if (rectangulos.Count >= MinimoDeRectangulos)
                return rectangulos;
        }

        throw new InvalidOperationException("El PDF del carné no tiene ningún flujo con los rectángulos del QR.");
    }

    private static double Numero(Group grupo) => double.Parse(grupo.Value, CultureInfo.InvariantCulture);

    private static Rect Normalizado(double x, double y, double ancho, double alto) =>
        new(ancho < 0 ? x + ancho : x, alto < 0 ? y + alto : y, Math.Abs(ancho), Math.Abs(alto));

    private static byte[] Descomprimir(byte[] flujo)
    {
        try
        {
            using var origen = new MemoryStream(flujo);
            using var zlib = new ZLibStream(origen, CompressionMode.Decompress);
            using var destino = new MemoryStream();
            zlib.CopyTo(destino);
            return destino.ToArray();
        }
        catch (InvalidDataException)
        {
            return flujo;
        }
    }

    /// <summary>La matriz de módulos del QR: el lado de un módulo es la menor dimensión de cualquier rectángulo.</summary>
    private static bool[,] Matriz(IReadOnlyList<Rect> rectangulos)
    {
        var lado = rectangulos.Min(r => Math.Min(r.Ancho, r.Alto));
        var minX = rectangulos.Min(r => r.X);
        var minY = rectangulos.Min(r => r.Y);
        var columnas = (int)Math.Round((rectangulos.Max(r => r.X + r.Ancho) - minX) / lado);
        var filas = (int)Math.Round((rectangulos.Max(r => r.Y + r.Alto) - minY) / lado);

        var matriz = new bool[filas, columnas];
        foreach (var r in rectangulos)
        {
            var c0 = (int)Math.Round((r.X - minX) / lado);
            var c1 = (int)Math.Round((r.X + r.Ancho - minX) / lado);
            var f0 = (int)Math.Round((r.Y - minY) / lado);
            var f1 = (int)Math.Round((r.Y + r.Alto - minY) / lado);
            for (var f = f0; f < f1; f++)
                for (var c = c0; c < c1; c++)
                    matriz[f, c] = true;
        }

        return matriz;
    }

    private static string? Decodificar(bool[,] matriz, bool volteadaEnVertical)
    {
        var filas = matriz.GetLength(0);
        var columnas = matriz.GetLength(1);
        var ancho = (columnas + (2 * ModulosDeSilencio)) * PixelesPorModulo;
        var alto = (filas + (2 * ModulosDeSilencio)) * PixelesPorModulo;
        var luminancias = new byte[ancho * alto];
        Array.Fill(luminancias, (byte)255);

        for (var f = 0; f < filas; f++)
            for (var c = 0; c < columnas; c++)
            {
                if (!matriz[volteadaEnVertical ? filas - 1 - f : f, c])
                    continue;

                var y0 = (f + ModulosDeSilencio) * PixelesPorModulo;
                var x0 = (c + ModulosDeSilencio) * PixelesPorModulo;
                for (var y = y0; y < y0 + PixelesPorModulo; y++)
                    for (var x = x0; x < x0 + PixelesPorModulo; x++)
                        luminancias[(y * ancho) + x] = 0;
            }

        var lector = new BarcodeReaderGeneric
        {
            AutoRotate = true,
            Options = new DecodingOptions { TryHarder = true, PossibleFormats = [BarcodeFormat.QR_CODE] },
        };
        var resultado = lector.Decode(new RGBLuminanceSource(luminancias, ancho, alto, RGBLuminanceSource.BitmapFormat.Gray8));
        return resultado?.Text;
    }
}
