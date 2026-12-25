namespace CaeManager.Infrastructure.Firmas;

/// <summary>Qué parte del archivo cubre el /ByteRange de una firma.</summary>
internal enum AlcanceFirmaPdf
{
    /// <summary>El rango no describe «todo el archivo hasta un final, salvo el /Contents de la firma».</summary>
    Incorrecto = 0,

    /// <summary>
    /// Cubre desde el principio hasta un final anterior al del archivo: es lo que le ocurre a una firma cuando
    /// se añade después una actualización incremental, por ejemplo otra firma.
    /// </summary>
    HastaUnaRevisionAnterior = 1,

    /// <summary>Cubre el archivo entero, salvo el /Contents de la propia firma.</summary>
    DocumentoCompleto = 2,
}

/// <summary>Cálculo puro, sin archivo: solo números.</summary>
internal static class CoberturaFirmaPdf
{
    /// <param name="longitudArchivo">Longitud del archivo en bytes.</param>
    /// <param name="byteRange">El /ByteRange tal como lo declara la firma: [inicio1 longitud1 inicio2 longitud2].</param>
    /// <param name="contents">
    /// Posición del literal /Contents de ese campo de firma, con sus delimitadores: desde el «&lt;» hasta el byte
    /// siguiente al «&gt;». <c>null</c> si no se pudo localizar; sin él no se afirma ninguna cobertura.
    /// </param>
    public static AlcanceFirmaPdf Calcular(
        long longitudArchivo, IReadOnlyList<int> byteRange, (long Inicio, long Fin)? contents)
    {
        if (contents is not { } literal || byteRange.Count != 4 || byteRange.Any(v => v < 0))
            return AlcanceFirmaPdf.Incorrecto;

        long inicio1 = byteRange[0], longitud1 = byteRange[1], inicio2 = byteRange[2], longitud2 = byteRange[3];
        var finTramo2 = inicio2 + longitud2;

        if (inicio1 != 0 || longitud1 != literal.Inicio || inicio2 != literal.Fin || finTramo2 > longitudArchivo)
            return AlcanceFirmaPdf.Incorrecto;

        return finTramo2 == longitudArchivo
            ? AlcanceFirmaPdf.DocumentoCompleto
            : AlcanceFirmaPdf.HastaUnaRevisionAnterior;
    }
}