using System.Security.Cryptography;
using CaeManager.Application.HerramientasPdf;

namespace CaeManager.Application.Common.Archivos;

/// <summary>
/// Un archivo del almacenamiento copiado a un <c>byte[]</c> para analizarlo (extracción por IA, clasificación), con su
/// reserva del presupuesto de memoria de documentos (<see cref="IPresupuestoMemoriaDocumentos"/>) <b>viva hasta que se
/// desecha</b>. Seguimiento de la revisión de Codex del 2026-11-01 (OWASP API4:2023, ASVS 4.0.3 V12.1.1 y V5.2.1,
/// CWE-400).
///
/// <para>
/// El flujo que devuelve <see cref="IFileStorageService.AbrirAsync"/> retiene su reserva solo mientras está abierto, y
/// quien lo copia lo cierra en cuanto termina; si el análisis se hace después con el <c>byte[]</c> a secas, ese
/// documento sigue en memoria sin que el presupuesto lo cuente, justo durante la parte larga y que más deriva de él
/// (texto, páginas rasterizadas, base64). Aquí la reserva del análisis se toma <b>antes</b> de la copia, con el
/// flujo aún abierto, y se devuelve al desechar: nunca hay un <c>byte[]</c> sin reserva.
/// </para>
/// </summary>
public sealed class LecturaAlmacenadaParaAnalisis : IDisposable
{
    /// <summary>
    /// Veces el tamaño del documento que el análisis tiene a la vez en memoria: el mismo factor que la lectura de la
    /// Subida múltiple y del alta individual (<c>SubidaMasiva.FactorMemoriaLectura</c>, en Web, que Application no puede
    /// referenciar): el original y lo que la extracción deriva de él.
    /// </summary>
    public const int FactorMemoriaAnalisis = 4;

    /// <summary>La detección puede transferir el saldo si el proceso sigue usando el PDF al cerrar el editor.</summary>
    public ReservaMemoriaDocumentos Reserva { get; }

    private LecturaAlmacenadaParaAnalisis(byte[] contenido, ReservaMemoriaDocumentos reserva)
    {
        Contenido = contenido;
        Reserva = reserva;
    }

    /// <summary>El archivo descifrado. Solo es válido, y solo está reservado, hasta que se desecha esta lectura.</summary>
    public byte[] Contenido { get; }

    /// <summary>Bytes que esta lectura descuenta ahora del presupuesto.</summary>
    public long BytesReservados => Reserva.Bytes;

    /// <summary>
    /// Abre el archivo, reserva su análisis y lo copia. Cierra siempre el flujo, y si algo falla después de reservar
    /// devuelve la reserva antes de propagar el fallo.
    /// </summary>
    /// <exception cref="FileNotFoundException">No existe o no es del Tenant activo.</exception>
    /// <exception cref="PresupuestoMemoriaAgotadoException">
    /// Sin hueco, al abrir o al reservar el análisis, o el flujo entrega más bytes que los reservados: es saturación
    /// transitoria o contenido fuera de lo declarado, y falla cerrado, sin dejar nada reservado.
    /// </exception>
    /// <exception cref="DocumentoMayorQueElPresupuestoException">Su análisis no cabe aunque no haya ningún otro.</exception>
    public static Task<LecturaAlmacenadaParaAnalisis> LeerAsync(
        IFileStorageService almacenamiento, IPresupuestoMemoriaDocumentos presupuesto, string archivoUrl,
        CancellationToken cancellationToken = default) =>
        LeerAsync(almacenamiento, presupuesto, archivoUrl, maximoBytes: null, cancellationToken);

    /// <summary>Abre esperando la reserva del almacenamiento y, si hay tope, lo comprueba antes y durante la copia.</summary>
    /// <exception cref="ArchivoAlmacenadoDemasiadoGrandeException">El contenido supera el tope de copia.</exception>
    internal static async Task<LecturaAlmacenadaParaAnalisis> LeerAsync(
        IFileStorageService almacenamiento, IPresupuestoMemoriaDocumentos presupuesto, string archivoUrl,
        long? maximoBytes, CancellationToken cancellationToken)
    {
        await using var flujo = await almacenamiento.AbrirAsync(archivoUrl, cancellationToken);
        return await CopiarReservandoAsync(
            flujo, presupuesto, maximoBytes ?? LimitesArchivoSubido.TamanoMaximoBytes, FactorMemoriaAnalisis, maximoBytes, cancellationToken);
    }

    /// <summary>
    /// Como <see cref="LeerAsync"/>, para quien acota cuánto puede leer (Unir PDF, con su total de 50 MB): el archivo se
    /// abre con <see cref="IFileStorageService.AbrirHastaAsync"/>, que lo rechaza por su tamaño almacenado antes de
    /// cargarlo, y la copia se corta en cuanto pasa de <paramref name="maximoBytes"/>, diga lo que diga el flujo de su
    /// longitud. La reserva es <paramref name="factorMemoria"/> veces lo que se copia.
    /// </summary>
    /// <exception cref="ArchivoAlmacenadoDemasiadoGrandeException">El archivo pasa de <paramref name="maximoBytes"/>.</exception>
    /// <exception cref="PresupuestoMemoriaAgotadoException">Sin hueco al abrir o al reservar la copia.</exception>
    public static async Task<LecturaAlmacenadaParaAnalisis> LeerHastaAsync(
        IFileStorageService almacenamiento, IPresupuestoMemoriaDocumentos presupuesto, string archivoUrl, long maximoBytes,
        int factorMemoria, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(factorMemoria, 1);
        await using var flujo = await AbrirConTopeAsync(almacenamiento, archivoUrl, maximoBytes, cancellationToken);
        return await CopiarReservandoAsync(flujo, presupuesto, maximoBytes, factorMemoria, tope: maximoBytes, cancellationToken);
    }

    /// <summary>Para comparar copias basta la huella. El flujo y su reserva se cierran aquí sin copiar el archivo.</summary>
    internal static async Task<string> HuellaSha256Async(
        IFileStorageService almacenamiento, string archivoUrl, long maximoBytes, CancellationToken cancellationToken)
    {
        await using var flujo = await AbrirConTopeAsync(almacenamiento, archivoUrl, maximoBytes, cancellationToken);
        return Convert.ToHexString(await SHA256.HashDataAsync(flujo, cancellationToken));
    }

    private static Task<Stream> AbrirConTopeAsync(
        IFileStorageService almacenamiento, string archivoUrl, long maximoBytes, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maximoBytes);
        return almacenamiento.AbrirHastaAsync(archivoUrl, maximoBytes, cancellationToken);
    }

    /// <param name="supuesto">Longitud que se reserva si el flujo no dice la suya.</param>
    /// <param name="tope">Con valor, pasar de él es un archivo demasiado grande, no una saturación del presupuesto.</param>
    private static async Task<LecturaAlmacenadaParaAnalisis> CopiarReservandoAsync(
        Stream flujo, IPresupuestoMemoriaDocumentos presupuesto, long supuesto, int factorMemoria, long? tope,
        CancellationToken cancellationToken)
    {
        // Un flujo que no dice su longitud se reserva por el peor caso, no por cero.
        var longitud = flujo.CanSeek ? flujo.Length : supuesto;
        if (longitud > tope)
            throw new ArchivoAlmacenadoDemasiadoGrandeException();
        // El flujo sigue abierto y retiene su claro: esperar hueco con esa reserva retenida haría que varias lecturas
        // se esperasen unas a otras hasta agotar el plazo y rechazasen trabajo que cabría por separado. Se amplía sin
        // esperar y sin recortar (TryReservar): si el análisis no cabe junto al flujo, se rechaza con la saturación
        // transitoria en vez de seguir con una reserva menor que su estimación.
        cancellationToken.ThrowIfCancellationRequested();
        if (flujo.CanSeek && longitud * (factorMemoria + 1) + FlujoConReservaDeGuardado.MargenCifradoBytes > presupuesto.Maximo)
            throw new DocumentoMayorQueElPresupuestoException();
        if (!presupuesto.TryReservar(longitud * factorMemoria, out var reserva))
            throw new PresupuestoMemoriaAgotadoException();

        try
        {
            // La copia se corta al llegar a lo reservado: un flujo que no dice su longitud (o que miente) y entrega más
            // que el máximo supuesto no puede crecer en memoria por encima de lo que el presupuesto cuenta.
            using var memoria = new MemoryStream(capacity: (int)Math.Min(longitud, Array.MaxLength));
            var bloque = new byte[Math.Min(81_920, Math.Max(1, longitud + 1))];
            while (true)
            {
                var leidos = await flujo.ReadAsync(bloque, cancellationToken);
                if (leidos == 0) break;

                if (memoria.Length + leidos > longitud)
                {
                    if (tope is not null && memoria.Length + leidos > tope)
                        throw new ArchivoAlmacenadoDemasiadoGrandeException();
                    throw new PresupuestoMemoriaAgotadoException();
                }

                memoria.Write(bloque, 0, leidos);
            }

            return new LecturaAlmacenadaParaAnalisis(memoria.ToArray(), reserva);
        }
        catch
        {
            reserva.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Analiza el archivo y desecha esta lectura al terminar, salvo que el proceso que recibió el PDF pueda seguir con él
    /// (<see cref="EntradaPdfRetenidaException"/>, que se propaga): entonces la reserva espera a que conste terminado.
    /// </summary>
    public async Task<T> AnalizarAsync<T>(Func<byte[], Task<T>> analizar)
    {
        var retenida = false;
        try
        {
            return await analizar(Contenido);
        }
        catch (EntradaPdfRetenidaException ex)
        {
            retenida = true;
            ex.RetenerHastaQueTermine(this);
            throw;
        }
        finally
        {
            if (!retenida)
                Dispose();
        }
    }

    public void Dispose() => Reserva.Dispose();
}
