using System.Buffers.Binary;
using System.Runtime.InteropServices;
using CaeManager.Application.Common;
using CaeManager.Application.Trabajadores.Extraccion;
using CaeManager.Domain.Common;
using CaeManager.Infrastructure.Firmas;

namespace CaeManager.Infrastructure.HerramientasPdf;

/// <summary>
/// Las respuestas del proceso aparte a las lecturas de un PDF. La petición es la de
/// <see cref="ProtocoloProcesoHerramientasPdf"/>, con un solo PDF. La respuesta lleva estado (1 byte, 0 éxito o 1 fallo) y,
/// si es un fallo, el índice de su código (1 byte): el texto lo pone el proceso web. Enteros en little-endian y cadenas como
/// longitud en caracteres (int32) y UTF-16, para que llegue lo mismo que salió del lector.
///
/// Como en el resto del protocolo, el proceso web no se fía: cada número se comprueba contra su tope antes de reservar nada
/// con él, y una respuesta que no cuadra hasta el último byte se da por ilegible.
/// </summary>
internal static class ProtocoloLecturaPdf
{
    public const int MaximoPaginas = 2000;

    /// <summary>Un documento de cientos de páginas ronda 1 MB de texto.</summary>
    public const int MaximoBytesTexto = 16 * 1024 * 1024;

    /// <summary>Estado, tipo, número de páginas y un byte por página.</summary>
    public const int MaximoBytesClasificacion = 1 + 1 + 4 + MaximoPaginas;

    /// <summary>Cada palabra lleva 32 bytes de caja, 4 de longitud y su texto: las 300.000 del tope, de unos 6 caracteres, son 14 MB.</summary>
    public const int MaximoBytesPalabras = 32 * 1024 * 1024;

    /// <summary>Un archivo real lleva una o pocas firmas, de unas decenas de KB cada una.</summary>
    public const int MaximoBytesFirmas = 16 * 1024 * 1024;

    public const int MaximoFirmas = 5_000;

    /// <summary>El SubFilter de una firma es un nombre corto; el de un PDF que no lo respeta se recorta.</summary>
    public const int MaximoCaracteresSubFilter = 200;

    private const byte Exito = 0;
    private const byte FalloDelPdf = 1;

    internal static readonly string[] CodigosTexto = ["ExtractorTextoDigital.ArchivoInvalido", "ExtractorTextoDigital.DemasiadasPaginas", ErroresLecturaPdf.PaginasIncompletas];

    internal static readonly string[] CodigosClasificacion = ["ClasificacionDocumento.ArchivoInvalido", "ClasificacionDocumento.DemasiadasPaginas", ErroresLecturaPdf.PaginasIncompletas];

    internal static readonly string[] CodigosFirmas = ["VerificadorFirmaPdf.ArchivoInvalido", "VerificadorFirmaPdf.DemasiadasPaginas", "VerificadorFirmaPdf.DemasiadosCampos"];

    internal static readonly string[] CodigosPalabras =
    [
        "ExtractorPalabrasPdf.ArchivoInvalido",
        "ExtractorPalabrasPdf.DemasiadasPaginas",
        "ExtractorPalabrasPdf.LimiteSuperado",
        ErroresLecturaPdf.PaginasIncompletas,
        "ExtractorPalabrasPdf.ArchivoDemasiadoGrande",
    ];

    public static void EscribirTexto(Stream destino, Result<IReadOnlyList<string>> resultado) =>
        Escribir(destino, resultado, CodigosTexto, (escritor, paginas) =>
        {
            escritor.Entero(paginas.Count);
            foreach (var pagina in paginas)
                escritor.Cadena(pagina);
        });

    public static Result<IReadOnlyList<string>>? LeerTexto(ReadOnlyMemory<byte> respuesta) =>
        Leer<IReadOnlyList<string>>(respuesta, CodigosTexto, (ref Lector lector) =>
        {
            var paginas = new string[lector.Entero(0, MaximoPaginas)];
            for (var i = 0; i < paginas.Length && lector.Cuadra; i++)
                paginas[i] = lector.Cadena();
            return paginas;
        });

    public static void EscribirPalabras(Stream destino, Result<IReadOnlyList<PaginaPdf>> resultado) =>
        Escribir(destino, resultado, CodigosPalabras, (escritor, paginas) =>
        {
            escritor.Entero(paginas.Count);
            foreach (var pagina in paginas)
            {
                escritor.Entero(pagina.Numero);
                escritor.Decimal(pagina.ProporcionImagen);
                escritor.Entero(pagina.PalabrasNoHorizontales);
                escritor.Entero(pagina.Palabras.Count);
                foreach (var palabra in pagina.Palabras)
                {
                    escritor.Decimal(palabra.Izquierda);
                    escritor.Decimal(palabra.Derecha);
                    escritor.Decimal(palabra.Inferior);
                    escritor.Decimal(palabra.Superior);
                    escritor.Cadena(palabra.Texto);
                }
            }
        });

    public static Result<IReadOnlyList<PaginaPdf>>? LeerPalabras(ReadOnlyMemory<byte> respuesta) =>
        Leer<IReadOnlyList<PaginaPdf>>(respuesta, CodigosPalabras, (ref Lector lector) =>
        {
            var numero = lector.Entero(0, LimitesLecturaPalabrasPdf.MaximoPaginas);
            var paginas = new List<PaginaPdf>(numero);
            var quedan = LimitesLecturaPalabrasPdf.MaximoPalabrasEnTotal;
            for (var i = 0; i < numero && lector.Cuadra; i++)
            {
                // La detección de bajas depende de que no falte ni se repita ninguna página.
                if (lector.Entero(1, LimitesLecturaPalabrasPdf.MaximoPaginas) != i + 1)
                    lector.NoCuadra();
                var proporcionImagen = lector.Decimal();
                var noHorizontales = lector.Entero(0, quedan);
                quedan -= noHorizontales;
                var palabras = new PalabraPdf[lector.Entero(0, quedan)];
                quedan -= palabras.Length;
                for (var j = 0; j < palabras.Length && lector.Cuadra; j++)
                {
                    var (izquierda, derecha, inferior, superior) = (lector.Decimal(), lector.Decimal(), lector.Decimal(), lector.Decimal());
                    palabras[j] = new PalabraPdf(lector.Cadena(), izquierda, derecha, inferior, superior);
                }

                paginas.Add(new PaginaPdf(i + 1, palabras, proporcionImagen, noHorizontales));
            }

            return paginas;
        });

    public static void EscribirClasificacion(Stream destino, Result<ClasificacionDocumentoDto> resultado) =>
        Escribir(destino, resultado, CodigosClasificacion, (escritor, clasificacion) =>
        {
            escritor.Byte((byte)clasificacion.Tipo);
            escritor.Entero(clasificacion.PaginasConTextoDigital.Count);
            foreach (var tieneTexto in clasificacion.PaginasConTextoDigital)
                escritor.Byte(tieneTexto ? (byte)1 : (byte)0);
        });

    public static Result<ClasificacionDocumentoDto>? LeerClasificacion(ReadOnlyMemory<byte> respuesta) =>
        Leer(respuesta, CodigosClasificacion, (ref Lector lector) =>
        {
            // Un PDF nunca se clasifica como imagen suelta: eso lo decide el proceso web por la extensión, sin abrirlo.
            var tipo = (TipoContenidoDocumento)lector.Byte((byte)TipoContenidoDocumento.Mixto);
            var paginas = new bool[lector.Entero(0, MaximoPaginas)];
            for (var i = 0; i < paginas.Length && lector.Cuadra; i++)
                paginas[i] = lector.Byte(1) == 1;
            return new ClasificacionDocumentoDto(tipo, paginas.Length, paginas);
        });

    public static void EscribirFirmas(Stream destino, Result<IReadOnlyList<FirmaSituadaPdf>> resultado) =>
        Escribir(destino, resultado, CodigosFirmas, (escritor, firmas) =>
        {
            escritor.Entero(firmas.Count);
            foreach (var firma in firmas)
            {
                escritor.Byte((byte)firma.Alcance);
                escritor.Cadena(firma.SubFilter.Length > MaximoCaracteresSubFilter ? firma.SubFilter[..MaximoCaracteresSubFilter] : firma.SubFilter);
                // Solo se mira el rango de cuatro enteros; cualquier otro ya viene sin contenido.
                var rango = firma.ByteRange.Length == 4 ? firma.ByteRange : [];
                escritor.Byte((byte)rango.Length);
                foreach (var valor in rango)
                    escritor.Entero(valor);
                escritor.Entero(firma.ContenidoCms?.Length ?? -1);
                if (firma.ContenidoCms is { } cms)
                    escritor.Bytes(cms);
            }
        });

    /// <param name="longitudPdf">La del PDF que se mandó: ningún rango con contenido puede salirse de él.</param>
    public static Result<IReadOnlyList<FirmaSituadaPdf>>? LeerFirmas(ReadOnlyMemory<byte> respuesta, int longitudPdf) =>
        Leer<IReadOnlyList<FirmaSituadaPdf>>(respuesta, CodigosFirmas, (ref Lector lector) =>
        {
            var numero = lector.Entero(0, MaximoFirmas);
            var firmas = new List<FirmaSituadaPdf>();
            for (var i = 0; i < numero && lector.Cuadra; i++)
            {
                var alcance = (AlcanceFirmaPdf)lector.Byte((byte)Enum.GetValues<AlcanceFirmaPdf>().Max());
                var subFilter = lector.Cadena();
                var valores = lector.Byte(4);
                var rango = new int[valores];
                for (var j = 0; j < valores; j++)
                    rango[j] = lector.Entero(int.MinValue, int.MaxValue);
                var bytesCms = lector.Entero(-1, MaximoBytesFirmas);
                var cms = bytesCms < 0 ? null : lector.Bytes(bytesCms);

                // Con ese rango se copian trozos del PDF: se vuelve a comprobar aquí, sin fiarse del otro lado.
                if (cms is not null && !VerificadorFirmaPdfService.ByteRangeEsValido(rango, longitudPdf))
                    lector.NoCuadra();
                firmas.Add(new FirmaSituadaPdf(rango, cms, subFilter, alcance));
            }

            return firmas;
        });

    internal static void Escribir<T>(Stream destino, Result<T> resultado, string[] codigos, Action<Escritor, T> cuerpo)
    {
        using var bufer = new BufferedStream(new SinCerrar(destino), 64 * 1024);
        if (resultado.EsFallido)
        {
            // Un código que no es de esta lectura no sale del lector; si saliera, es un PDF que no se pudo leer.
            bufer.Write([FalloDelPdf, (byte)Math.Max(0, Array.IndexOf(codigos, resultado.Error.Codigo))]);
            return;
        }

        bufer.WriteByte(Exito);
        cuerpo(new Escritor(bufer), resultado.Valor);
    }

    internal delegate T LecturaDelCuerpo<T>(ref Lector lector);

    internal static Result<T>? Leer<T>(ReadOnlyMemory<byte> respuesta, string[] codigos, LecturaDelCuerpo<T> cuerpo,
        Func<string, string>? mensajeDe = null)
    {
        var bytes = respuesta.Span;
        if (bytes.Length == 2 && bytes[0] == FalloDelPdf)
            return bytes[1] < codigos.Length ? Result.Fallo<T>(Error.Crear(codigos[bytes[1]], (mensajeDe ?? MensajeDe)(codigos[bytes[1]]))) : null;
        if (bytes.Length < 1 || bytes[0] != Exito)
            return null;

        var lector = new Lector(bytes[1..]);
        var valor = cuerpo(ref lector);
        return lector.HaTerminado ? Result.Exito(valor) : null;
    }

    internal static string MensajeDe(string codigo) => codigo switch
    {
        ErroresLecturaPdf.LimiteSuperado => ErroresLecturaPdf.MensajeLimiteSuperado,
        ErroresLecturaPdf.PaginasIncompletas => ErroresLecturaPdf.MensajePaginasIncompletas,
        "VerificadorFirmaPdf.DemasiadosCampos" => "Este archivo tiene demasiados campos para comprobar todas sus firmas.",
        "ExtractorTextoDigital.ArchivoInvalido" => "No pudimos leer el texto de este archivo.",
        "ClasificacionDocumento.ArchivoInvalido" => "No pudimos leer este archivo para clasificarlo.",
        "VerificadorFirmaPdf.ArchivoInvalido" => "No pudimos leer este archivo como PDF.",
        _ when !codigo.StartsWith("ExtractorPalabrasPdf.", StringComparison.Ordinal) && codigo.EndsWith(".DemasiadasPaginas", StringComparison.Ordinal) =>
            $"Este archivo declara más de {MaximoPaginas} páginas y no se puede procesar.",
        _ => "No pudimos leer el texto de este archivo.",
    };

    internal sealed class Escritor(Stream destino)
    {
        public void Byte(byte valor) => destino.WriteByte(valor);

        public void Entero(int valor)
        {
            Span<byte> bytes = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(bytes, valor);
            destino.Write(bytes);
        }

        public void Decimal(double valor)
        {
            Span<byte> bytes = stackalloc byte[8];
            BinaryPrimitives.WriteDoubleLittleEndian(bytes, valor);
            destino.Write(bytes);
        }

        public void Cadena(string texto)
        {
            Entero(texto.Length);
            destino.Write(MemoryMarshal.AsBytes(texto.AsSpan()));
        }

        /// <summary>Distingue la cadena vacía de la que no hay.</summary>
        public void CadenaONada(string? texto)
        {
            Byte(texto is null ? (byte)0 : (byte)1);
            if (texto is not null)
                Cadena(texto);
        }

        public void Bytes(byte[] valor) => destino.Write(valor);
    }

    /// <summary>Lee en orden y, en cuanto algo no cuadra, deja de avanzar y devuelve ceros: quien llama mira <see cref="Cuadra"/>.</summary>
    internal ref struct Lector(ReadOnlySpan<byte> bytes)
    {
        private ReadOnlySpan<byte> _resto = bytes;

        public bool Cuadra { get; private set; } = true;

        public readonly bool HaTerminado => Cuadra && _resto.IsEmpty;

        public void NoCuadra() => Cuadra = false;

        private ReadOnlySpan<byte> Tomar(int cantidad)
        {
            if (!Cuadra || cantidad > _resto.Length)
            {
                Cuadra = false;
                return [];
            }

            var tomado = _resto[..cantidad];
            _resto = _resto[cantidad..];
            return tomado;
        }

        public byte Byte(byte maximo)
        {
            if (Tomar(1) is not [var valor] || valor > maximo)
            {
                Cuadra = false;
                return 0;
            }

            return valor;
        }

        public int Entero(int minimo, int maximo)
        {
            var bytes = Tomar(4);
            if (bytes.IsEmpty)
                return 0;

            var valor = BinaryPrimitives.ReadInt32LittleEndian(bytes);
            if (valor >= minimo && valor <= maximo)
                return valor;

            Cuadra = false;
            return 0;
        }

        public double Decimal()
        {
            var bytes = Tomar(8);
            return bytes.IsEmpty ? 0 : BinaryPrimitives.ReadDoubleLittleEndian(bytes);
        }

        public string Cadena() => new(MemoryMarshal.Cast<byte, char>(Tomar(2 * Entero(0, _resto.Length / 2))));

        public string? CadenaONada() => Byte(1) == 1 ? Cadena() : null;

        public Guid Id() => Tomar(16) is { Length: 16 } bytes ? new Guid(bytes) : Guid.Empty;

        public byte[] Bytes(int cantidad) => Tomar(cantidad).ToArray();
    }

    /// <summary>Para que desechar el búfer vacíe lo que lleva sin cerrar la salida estándar.</summary>
    private sealed class SinCerrar(Stream destino) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => destino.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => destino.Write(buffer, offset, count);
        public override void Write(ReadOnlySpan<byte> buffer) => destino.Write(buffer);
    }
}
