using System.Buffers.Binary;
using CaeManager.Application.Common;
using CaeManager.Application.HerramientasPdf;
using CaeManager.Domain.Common;

namespace CaeManager.Infrastructure.HerramientasPdf;

/// <summary>
/// Lo que viaja entre el proceso web y el proceso aparte que abre PDF ajenos, en binario por la entrada y la salida
/// estándar. Enteros en little-endian.
///
/// Petición: operación (1 byte), número de PDF (int32), solo al extraer un tramo sus parámetros (página inicial y final,
/// int32, y cota, int64) y, por cada PDF, su longitud (int32) y sus bytes.
/// En las subidas el hijo confirma cada entrada con un byte: incorporada, y si lleva firma digital, no la lleva o no se sabe
/// (<see cref="FirmaDeEntradaIncorporada"/>), o el motivo de rechazo. Si la entrada es una sola y lleva firma, dice además si
/// se puede guardar tal como llegó.
/// Tras la última confirmación correcta envía el PDF y al final su longitud (int32, sin las confirmaciones).
/// Solo se acepta si el hijo termina con código cero y la longitud coincide con los bytes recibidos del PDF.
/// En Unir y Dividir la respuesta lleva estado (1 byte, 0 éxito o 1 fallo). Un fallo lleva solo el código (1 byte, índice en
/// <see cref="CodigosDeFallo"/> o, en Dividir, en <see cref="CodigosDeFalloDivision"/>): el texto lo pone el proceso web.
/// Una inspección con éxito lleva páginas (int32), firmado (1 byte) y bytes de estructura (int64); una unión, páginas
/// (int32), longitud (int32) y el PDF unido; una apertura para dividir, páginas (int32) y firmado (1 byte); un tramo,
/// longitud (int32) y el PDF del tramo.
///
/// El proceso web no se fía de la respuesta: un PDF hostil ha pasado por el otro lado. Cada campo se comprueba contra los
/// topes de <see cref="LimitesUnionPdf"/> y una respuesta que no cuadra se trata como ilegible.
/// </summary>
internal static class ProtocoloProcesoHerramientasPdf
{
    public const byte OperacionInspeccionar = 1;
    public const byte OperacionUnir = 2;
    public const byte OperacionAbrirParaDividir = 3;
    public const byte OperacionExtraerTramo = 4;
    public const byte OperacionSubida = 5;
    public const byte OperacionSubidaConPaginas = 6;

    /// <summary>Como <see cref="OperacionInspeccionar"/>, con el tope de páginas de la firma en campo.</summary>
    public const byte OperacionInspeccionarParaFirmar = 7;

    // Las lecturas de los análisis: un solo PDF, y su respuesta en ProtocoloLecturaPdf.
    public const byte OperacionLeerTexto = 8;
    public const byte OperacionClasificar = 9;
    public const byte OperacionLocalizarFirmas = 10;
    public const byte OperacionLeerPalabras = 11;

    // El PDF de una plantilla, los formularios de Centro, la firma en campo y las páginas en imagen; parámetros y respuesta, en ProtocoloPlantillaPdf.
    public const byte OperacionMedirPaginas = 12;
    public const byte OperacionLeerCampos = 13;
    public const byte OperacionRellenar = 14;
    public const byte OperacionRasterizar = 15;
    public const byte OperacionComponerFormulario = 16;
    public const byte OperacionEstamparFirma = 17;

    // Los límites de la selección se comprueban antes de convertir. El formulario individual admite
    // hasta veinte originales de 10 MiB y un Word o una imagen pueden crecer al convertirse.
    public const int MaximoBytesPdfSubida = LimitesUnionPdf.MaximoFicheros * LimitesArchivoSubido.TamanoMaximoBytes;

    /// <summary>
    /// El PDF más grande que se manda a leer: el mayor que puede quedar guardado, el combinado de una subida. Lo que pese al
    /// abrirlo lo acota la memoria del proceso.
    /// </summary>
    public const long MaximoBytesPdfLectura = MaximoBytesPdfSubida;

    /// <summary>Lo que ocupan, como mucho, los parámetros que acompañan a un PDF: valores e imágenes de los elementos de una plantilla.</summary>
    public const int MaximoBytesParametros = 32 * 1024 * 1024;

    public const int BytesLongitudSubida = sizeof(int);
    public const int MaximoPaginasSubida = 2000;
    public const byte Incorporado = 0;
    public const byte ExcesoPaginas = 1;
    public const byte SinPaginas = 2;
    public const byte NoConvertible = 3;
    public const byte IncorporadoConFirma = 4;
    public const byte IncorporadoSinSaberFirma = 5;

    /// <summary>Solo con una única entrada (<see cref="ConservacionPdfFirmado"/>).</summary>
    public const byte IncorporadoConFirmaQueSeConserva = 6;

    /// <summary>El archivo dice tener más páginas de las que se encuentran: copiar las que hay lo daría por entero.</summary>
    public const byte FaltanPaginas = 7;

    /// <summary>La firma de una entrada de subida incorporada, o <c>null</c> si el estado es un rechazo.</summary>
    public static FirmaEnArchivoSubido? FirmaDeEntradaIncorporada(byte estado) => estado switch
    {
        Incorporado => FirmaEnArchivoSubido.SinFirma,
        IncorporadoConFirma => FirmaEnArchivoSubido.ConFirma,
        IncorporadoSinSaberFirma => FirmaEnArchivoSubido.NoSeSabe,
        IncorporadoConFirmaQueSeConserva => FirmaEnArchivoSubido.ConFirmaQueSeConserva,
        _ => null,
    };

    private const byte EstadoExito = 0;
    private const byte EstadoFallo = 1;

    /// <summary>Con lo que empieza todo PDF (ISO 32000-1, 7.5.2): el padre lo exige al contenido de una unión.</summary>
    internal static ReadOnlySpan<byte> CabeceraPdf => "%PDF-"u8;

    /// <summary>Los únicos códigos que el proceso aparte puede devolver: los de una entrada que dependen del PDF.</summary>
    internal static readonly string[] CodigosDeFallo =
    [
        ErroresUnirPdf.ConContrasena,
        ErroresUnirPdf.Ilegible,
        ErroresUnirPdf.DemasiadoGrande,
        ErroresUnirPdf.DemasiadasPaginas,
        ErroresUnirPdf.DemasiadoComplejo,
        ErroresUnirPdf.FaltanPaginas,
    ];

    /// <summary>Los códigos que el proceso aparte puede devolver al dividir: los de una entrada que dependen del PDF.</summary>
    internal static readonly string[] CodigosDeFalloDivision =
    [
        ErroresDivisorPdf.ConContrasena,
        ErroresDivisorPdf.Ilegible,
        ErroresDivisorPdf.DemasiadoGrande,
        ErroresDivisorPdf.DemasiadasPaginas,
        ErroresDivisorPdf.DemasiadoComplejo,
        ErroresDivisorPdf.RangoInvalido,
        ErroresDivisorPdf.FaltanPaginas,
    ];

    /// <summary>Lo más que ocupa la respuesta a una apertura para dividir.</summary>
    public const int MaximoBytesRespuestaApertura = 64;

    /// <summary>La cota más alta que se admite para un tramo: la del original más grande que se puede dividir.</summary>
    public static readonly long MaximaCotaTramo = LimitesDivisionPdf.TamanoMaximoTramo(LimitesDivisionPdf.TamanoMaximoOriginalBytes);

    /// <summary>Lo más que ocupa la respuesta a un tramo con esta cota: el tramo y su cabecera.</summary>
    public static int MaximoBytesRespuestaTramo(long cota) => (int)LimitesDivisionPdf.BytesRespuestaTramo(Math.Min(cota, MaximaCotaTramo));

    /// <summary>Lo más que ocupa la respuesta a una inspección.</summary>
    public const int MaximoBytesRespuestaInspeccion = 64;

    /// <summary>
    /// Lo más que ocupa la respuesta a una unión: el unido copia las páginas de PDF que juntos no pasan del total, así que el
    /// doble del total, con su cabecera, ya es holgura.
    /// </summary>
    public const int MaximoBytesRespuestaUnion = (int)(2 * LimitesUnionPdf.TamanoMaximoTotalBytes) + 64;

    /// <param name="Tramo">Solo al extraer un tramo.</param>
    public sealed record Peticion(byte Operacion, IReadOnlyList<byte[]> Pdfs, ParametrosTramo? Tramo = null, int CantidadSubida = 0);

    /// <summary>Páginas (desde 1, ambas incluidas) y cota en bytes del tramo que se extrae.</summary>
    public sealed record ParametrosTramo(int PaginaInicial, int PaginaFinal, long Cota);

    public static async Task EscribirPeticionTramoAsync(Stream destino, byte[] pdf, ParametrosTramo tramo, CancellationToken cancellationToken)
    {
        var cabecera = new byte[5 + 16];
        cabecera[0] = OperacionExtraerTramo;
        BinaryPrimitives.WriteInt32LittleEndian(cabecera.AsSpan(1), 1);
        BinaryPrimitives.WriteInt32LittleEndian(cabecera.AsSpan(5), tramo.PaginaInicial);
        BinaryPrimitives.WriteInt32LittleEndian(cabecera.AsSpan(9), tramo.PaginaFinal);
        BinaryPrimitives.WriteInt64LittleEndian(cabecera.AsSpan(13), tramo.Cota);
        await destino.WriteAsync(cabecera, cancellationToken);

        var longitud = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(longitud, pdf.Length);
        await destino.WriteAsync(longitud, cancellationToken);
        await destino.WriteAsync(pdf, cancellationToken);
        await destino.FlushAsync(cancellationToken);
    }

    public static async Task EscribirPeticionAsync(Stream destino, byte operacion, IReadOnlyList<byte[]> pdfs, CancellationToken cancellationToken)
    {
        var cabecera = new byte[5];
        cabecera[0] = operacion;
        BinaryPrimitives.WriteInt32LittleEndian(cabecera.AsSpan(1), pdfs.Count);
        await destino.WriteAsync(cabecera, cancellationToken);

        var longitud = new byte[4];
        foreach (var pdf in pdfs)
        {
            BinaryPrimitives.WriteInt32LittleEndian(longitud, pdf.Length);
            await destino.WriteAsync(longitud, cancellationToken);
            await destino.WriteAsync(pdf, cancellationToken);
        }

        await destino.FlushAsync(cancellationToken);
    }

    /// <summary>
    /// Lee la petición en el proceso aparte, con los mismos topes que el proceso web ya aplicó (número de PDF y total de
    /// bytes) para no reservar a ciegas lo que diga una cabecera. <c>null</c> si no cuadra.
    /// </summary>
    public static Peticion? LeerPeticion(Stream origen)
    {
        Span<byte> cabecera = stackalloc byte[5];
        if (!LeerExacto(origen, cabecera))
            return null;

        var operacion = cabecera[0];
        var numero = BinaryPrimitives.ReadInt32LittleEndian(cabecera[1..]);
        // El hijo lee las entradas de subida una a una y confirma cada importación por la salida estándar.
        if (operacion is OperacionSubida or OperacionSubidaConPaginas)
            return numero is >= 1 and <= LimitesUnionPdf.MaximoFicheros
                ? new Peticion(operacion, [], CantidadSubida: numero) : null;

        var valido = operacion switch
        {
            OperacionInspeccionar or OperacionInspeccionarParaFirmar or OperacionAbrirParaDividir or OperacionExtraerTramo
                or OperacionLeerTexto or OperacionClasificar or OperacionLocalizarFirmas or OperacionLeerPalabras
                or OperacionMedirPaginas or OperacionLeerCampos => numero == 1,
            // El PDF y sus parámetros.
            OperacionRellenar or OperacionRasterizar or OperacionComponerFormulario or OperacionEstamparFirma => numero == 2,
            OperacionUnir => numero is >= 1 and <= LimitesUnionPdf.MaximoFicheros,
            _ => false,
        };
        if (!valido)
            return null;

        ParametrosTramo? tramo = null;
        if (operacion == OperacionExtraerTramo)
        {
            Span<byte> parametros = stackalloc byte[16];
            if (!LeerExacto(origen, parametros))
                return null;

            tramo = new ParametrosTramo(
                BinaryPrimitives.ReadInt32LittleEndian(parametros),
                BinaryPrimitives.ReadInt32LittleEndian(parametros[4..]),
                BinaryPrimitives.ReadInt64LittleEndian(parametros[8..]));
            if (tramo.PaginaInicial < 1 || tramo.PaginaFinal < tramo.PaginaInicial || tramo.Cota < 1 || tramo.Cota > MaximaCotaTramo)
                return null;
        }

        var maximoTotal = operacion switch
        {
            OperacionUnir or OperacionInspeccionar or OperacionInspeccionarParaFirmar => LimitesUnionPdf.TamanoMaximoTotalBytes,
            OperacionLeerTexto or OperacionClasificar or OperacionLocalizarFirmas or OperacionLeerPalabras
                or OperacionMedirPaginas or OperacionLeerCampos => MaximoBytesPdfLectura,
            OperacionRellenar or OperacionRasterizar or OperacionComponerFormulario or OperacionEstamparFirma => MaximoBytesPdfLectura + MaximoBytesParametros,
            _ => LimitesDivisionPdf.TamanoMaximoOriginalBytes,
        };
        var pdfs = new List<byte[]>(numero);
        long total = 0;
        Span<byte> longitud = stackalloc byte[4];
        for (var i = 0; i < numero; i++)
        {
            if (!LeerExacto(origen, longitud))
                return null;

            var bytes = BinaryPrimitives.ReadInt32LittleEndian(longitud);
            total += bytes;
            if (bytes < 0 || total > maximoTotal)
                return null;

            var pdf = new byte[bytes];
            if (!LeerExacto(origen, pdf))
                return null;
            pdfs.Add(pdf);
        }

        // Nada detrás de la petición.
        return origen.ReadByte() == -1 ? new Peticion(operacion, pdfs, tramo) : null;
    }

    public static void EscribirInspeccion(Stream destino, Result<InfoPdfParaUnir> resultado)
    {
        if (!EscribirSiFallo(destino, resultado))
        {
            Span<byte> cuerpo = stackalloc byte[1 + 4 + 1 + 8];
            cuerpo[0] = EstadoExito;
            BinaryPrimitives.WriteInt32LittleEndian(cuerpo[1..], resultado.Valor.NumeroPaginas);
            cuerpo[5] = resultado.Valor.EstaFirmado ? (byte)1 : (byte)0;
            BinaryPrimitives.WriteInt64LittleEndian(cuerpo[6..], resultado.Valor.BytesEstructura);
            destino.Write(cuerpo);
        }

        destino.Flush();
    }

    public static void EscribirUnion(Stream destino, Result<PdfUnido> resultado)
    {
        if (!EscribirSiFallo(destino, resultado))
        {
            Span<byte> cabecera = stackalloc byte[1 + 4 + 4];
            cabecera[0] = EstadoExito;
            BinaryPrimitives.WriteInt32LittleEndian(cabecera[1..], resultado.Valor.NumeroPaginas);
            BinaryPrimitives.WriteInt32LittleEndian(cabecera[5..], resultado.Valor.Contenido.Length);
            destino.Write(cabecera);
            destino.Write(resultado.Valor.Contenido);
        }

        destino.Flush();
    }

    public static void EscribirApertura(Stream destino, Result<(int NumeroPaginas, bool EstaFirmado)> resultado)
    {
        if (!EscribirSiFallo(destino, resultado, CodigosDeFalloDivision, ErroresDivisorPdf.Ilegible))
        {
            Span<byte> cuerpo = stackalloc byte[1 + 4 + 1];
            cuerpo[0] = EstadoExito;
            BinaryPrimitives.WriteInt32LittleEndian(cuerpo[1..], resultado.Valor.NumeroPaginas);
            cuerpo[5] = resultado.Valor.EstaFirmado ? (byte)1 : (byte)0;
            destino.Write(cuerpo);
        }

        destino.Flush();
    }

    public static void EscribirTramo(Stream destino, Result<byte[]> resultado)
    {
        if (!EscribirSiFallo(destino, resultado, CodigosDeFalloDivision, ErroresDivisorPdf.Ilegible))
        {
            Span<byte> cabecera = stackalloc byte[1 + 4];
            cabecera[0] = EstadoExito;
            BinaryPrimitives.WriteInt32LittleEndian(cabecera[1..], resultado.Valor.Length);
            destino.Write(cabecera);
            destino.Write(resultado.Valor);
        }

        destino.Flush();
    }

    /// <summary>La apertura para dividir que devolvió el proceso aparte, o <c>null</c> si la respuesta no cuadra.</summary>
    public static Result<(int NumeroPaginas, bool EstaFirmado)>? LeerApertura(ReadOnlyMemory<byte> respuesta)
    {
        var bytes = respuesta.Span;
        if (LeerFallo<(int, bool)>(bytes, CodigosDeFalloDivision, out var fallo))
            return fallo;

        if (bytes.Length != 6 || bytes[0] != EstadoExito || bytes[5] > 1)
            return null;

        var paginas = BinaryPrimitives.ReadInt32LittleEndian(bytes[1..]);
        if (paginas is < 1 or > CaeManager.Application.Trabajadores.Extraccion.LimitesLecturaPalabrasPdf.MaximoPaginas)
            return null;

        return Result.Exito((paginas, bytes[5] == 1));
    }

    /// <summary>
    /// El tramo que devolvió el proceso aparte, o <c>null</c> si la respuesta no cuadra: tampoco si pasa de la cota pedida,
    /// aunque el lanzador ya corta la salida que pasa de lo que cabe en ella.
    /// </summary>
    public static Result<byte[]>? LeerTramo(ReadOnlyMemory<byte> respuesta, long cota)
    {
        var bytes = respuesta.Span;
        if (LeerFallo<byte[]>(bytes, CodigosDeFalloDivision, out var fallo))
            return fallo;

        if (bytes.Length < 5 || bytes[0] != EstadoExito)
            return null;

        var longitud = BinaryPrimitives.ReadInt32LittleEndian(bytes[1..]);
        if (longitud <= 0 || longitud > cota || longitud != bytes.Length - 5 || !bytes[5..].StartsWith(CabeceraPdf))
            return null;

        return Result.Exito(respuesta[5..].ToArray());
    }

    /// <summary>La inspección que devolvió el proceso aparte, o <c>null</c> si la respuesta no cuadra.</summary>
    public static Result<InfoPdfParaUnir>? LeerInspeccion(ReadOnlyMemory<byte> respuesta) =>
        LeerInspeccion(respuesta, LimitesUnionPdf.MaximoPaginasTotales);

    /// <summary>Lo mismo para <see cref="OperacionInspeccionarParaFirmar"/>.</summary>
    public static Result<InfoPdfParaUnir>? LeerInspeccionParaFirmar(ReadOnlyMemory<byte> respuesta) =>
        LeerInspeccion(respuesta, LimitesUnionPdf.MaximoPaginasFirmaEnCampo);

    private static Result<InfoPdfParaUnir>? LeerInspeccion(ReadOnlyMemory<byte> respuesta, int maximoPaginas)
    {
        var bytes = respuesta.Span;
        if (LeerFallo<InfoPdfParaUnir>(bytes, out var fallo))
            return fallo;

        if (bytes.Length != 14 || bytes[0] != EstadoExito || bytes[5] > 1)
            return null;

        var paginas = BinaryPrimitives.ReadInt32LittleEndian(bytes[1..]);
        var estructura = BinaryPrimitives.ReadInt64LittleEndian(bytes[6..]);
        if (paginas < 0 || paginas > maximoPaginas || estructura is < 0 or > LimitesUnionPdf.MaximoBytesEstructuraPorPdf)
            return null;

        return Result.Exito(new InfoPdfParaUnir(paginas, bytes[5] == 1, estructura));
    }

    /// <summary>La unión que devolvió el proceso aparte, o <c>null</c> si la respuesta no cuadra.</summary>
    public static Result<PdfUnido>? LeerUnion(ReadOnlyMemory<byte> respuesta)
    {
        var bytes = respuesta.Span;
        if (LeerFallo<PdfUnido>(bytes, out var fallo))
            return fallo;

        if (bytes.Length < 9 || bytes[0] != EstadoExito)
            return null;

        var paginas = BinaryPrimitives.ReadInt32LittleEndian(bytes[1..]);
        var longitud = BinaryPrimitives.ReadInt32LittleEndian(bytes[5..]);
        if (paginas is < 1 or > LimitesUnionPdf.MaximoPaginasTotales || longitud <= 0 || longitud != bytes.Length - 9)
            return null;

        // Lo que se entrega como PDF tiene que empezar como uno: el padre no da por bueno cualquier contenido del hijo.
        if (!bytes[9..].StartsWith(CabeceraPdf))
            return null;

        return Result.Exito(new PdfUnido(respuesta[9..].ToArray(), paginas));
    }

    private static bool EscribirSiFallo<T>(Stream destino, Result<T> resultado) =>
        EscribirSiFallo(destino, resultado, CodigosDeFallo, ErroresUnirPdf.Ilegible);

    private static bool EscribirSiFallo<T>(Stream destino, Result<T> resultado, string[] codigos, string ilegible)
    {
        if (resultado.EsExitoso)
            return false;

        var indice = Array.IndexOf(codigos, resultado.Error.Codigo);
        // Un código que no es de una entrada no sale del motor; si saliera, es un PDF que no se pudo leer.
        destino.Write([EstadoFallo, (byte)(indice < 0 ? Array.IndexOf(codigos, ilegible) : indice)]);
        return true;
    }

    private static bool LeerFallo<T>(ReadOnlySpan<byte> bytes, out Result<T>? fallo) => LeerFallo(bytes, CodigosDeFallo, out fallo);

    private static bool LeerFallo<T>(ReadOnlySpan<byte> bytes, string[] codigos, out Result<T>? fallo)
    {
        fallo = null;
        if (bytes.Length != 2 || bytes[0] != EstadoFallo)
            return false;

        if (bytes[1] < codigos.Length)
            fallo = Result.Fallo<T>(Error.Crear(codigos[bytes[1]], MensajeDe(codigos[bytes[1]])));
        return fallo is not null;
    }

    internal static string MensajeDe(string codigo) => codigo switch
    {
        ErroresUnirPdf.ConContrasena => "El PDF tiene contraseña.",
        ErroresUnirPdf.DemasiadoGrande => "El PDF supera el tamaño máximo.",
        ErroresUnirPdf.DemasiadasPaginas => "El PDF tiene demasiadas páginas.",
        ErroresUnirPdf.DemasiadoComplejo => "El PDF es demasiado complejo para unirlo.",
        ErroresUnirPdf.TiempoAgotado => "El análisis del PDF ha tardado demasiado.",
        ErroresDivisorPdf.ConContrasena => "El PDF tiene contraseña.",
        ErroresDivisorPdf.DemasiadoGrande => "El PDF o el tramo supera el tamaño que se puede preparar.",
        ErroresDivisorPdf.DemasiadasPaginas => "El PDF tiene demasiadas páginas.",
        ErroresDivisorPdf.DemasiadoComplejo => "El PDF es demasiado complejo para procesarlo.",
        ErroresDivisorPdf.RangoInvalido => "Las páginas no están en el PDF.",
        ErroresUnirPdf.FaltanPaginas or ErroresDivisorPdf.FaltanPaginas => "Al PDF le faltan páginas.",
        _ => "No hemos podido leer este PDF.",
    };

    private static bool LeerExacto(Stream origen, Span<byte> destino)
    {
        try
        {
            origen.ReadExactly(destino);
            return true;
        }
        catch (EndOfStreamException)
        {
            return false;
        }
    }
}
