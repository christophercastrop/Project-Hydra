using System.Buffers.Binary;
using System.Runtime.ExceptionServices;
using CaeManager.Application.Common;
using CaeManager.Application.HerramientasPdf;
using Microsoft.Extensions.Logging;
using static CaeManager.Infrastructure.HerramientasPdf.ProtocoloProcesoHerramientasPdf;

namespace CaeManager.Infrastructure.HerramientasPdf;

public sealed class CombinadorPdfSubida(
    OpcionesProcesoHerramientasPdf opciones, LimitadorProcesosAislados limitador,
    ILanzadorProcesoAislado lanzador, ILogger<CombinadorPdfSubida> registro) : ICombinadorPdfSubida
{
    private readonly EjecutorProcesoHerramientasPdf _ejecutor = new(opciones, limitador, lanzador, registro);

    public async Task<PdfCombinado> CombinarAsync(int cantidad, long bytesEntrada, Func<int, CancellationToken, Task<byte[]>> obtenerPdf,
        bool exigirPaginas, Action<int?>? alCambiarOrigen, CancellationToken cancellationToken)
    {
        if (cantidad is < 1 or > LimitesUnionPdf.MaximoFicheros)
            throw new InvalidDataException("La cantidad de archivos no es válida.");

        var confirmaciones = Enumerable.Range(0, cantidad)
            .Select(_ => new TaskCompletionSource<byte>(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        ExceptionDispatchInfo? falloConversion = null;
        int? origen = null;

        async Task EscribirAsync(Stream entrada, CancellationToken plazo)
        {
            var cabecera = new byte[5];
            cabecera[0] = exigirPaginas ? OperacionSubidaConPaginas : OperacionSubida;
            BinaryPrimitives.WriteInt32LittleEndian(cabecera.AsSpan(1), cantidad);
            await entrada.WriteAsync(cabecera, plazo);

            var longitud = new byte[4];
            for (var i = 0; i < cantidad; i++)
            {
                origen = i;
                byte[] pdf;
                try
                {
                    pdf = await obtenerPdf(i, plazo);
                    if (pdf.Length > MaximoBytesPdfSubida)
                        throw new InvalidDataException("El archivo convertido es demasiado grande.");
                }
                catch (Exception ex)
                {
                    // Conservar el motivo del fallo de la imagen. Al cerrar la entrada, el hijo descarta el lote.
                    falloConversion = ExceptionDispatchInfo.Capture(ex);
                    return;
                }

                BinaryPrimitives.WriteInt32LittleEndian(longitud, pdf.Length);
                await entrada.WriteAsync(longitud, plazo);
                await entrada.WriteAsync(pdf, plazo);
                await entrada.FlushAsync(plazo);
                if (FirmaDeEntradaIncorporada(await confirmaciones[i].Task.WaitAsync(plazo)) is null)
                    return;
            }
            origen = null;
        }

        var maximoBytesSalida = cantidad + MaximoBytesPdfSubida + BytesLongitudSubida;
        var salida = await _ejecutor.EjecutarAsync(EscribirAsync, opciones.TiempoMaximoUnir,
            maximoBytesSalida, cancellationToken, confirmaciones, bytesEntrada);
        cancellationToken.ThrowIfCancellationRequested();
        alCambiarOrigen?.Invoke(origen);
        if (salida.Desenlace != DesenlaceProcesoAislado.TiempoAgotado)
            falloConversion?.Throw();

        if (salida.Desenlace != DesenlaceProcesoAislado.Terminado ||
            salida.CodigoSalida != ProcesoHerramientasPdf.CodigoRespuestaEscrita)
            throw new InvalidDataException("No se pudo procesar el PDF.");

        return LeerRespuesta(salida.Salida.Span, cantidad);
    }

    private static PdfCombinado LeerRespuesta(ReadOnlySpan<byte> respuesta, int cantidad)
    {
        var firmas = new FirmaEnArchivoSubido[cantidad];
        for (var i = 0; i < cantidad; i++)
        {
            if (respuesta.Length <= i)
                throw new InvalidDataException("Respuesta incompleta.");
            if (respuesta[i] == FaltanPaginas)
                throw new PdfConPaginasPerdidasException(i);
            firmas[i] = FirmaDeEntradaIncorporada(respuesta[i])
                ?? throw new InvalidDataException(respuesta[i] switch
                {
                    ExcesoPaginas => $"El documento combinado supera el máximo de {MaximoPaginasSubida} páginas admitidas y no se puede procesar.",
                    SinPaginas => "El archivo no contiene páginas.",
                    _ => "No se pudo procesar el PDF.",
                });
        }

        var resultado = respuesta[cantidad..];
        var bytesPdf = resultado.Length - BytesLongitudSubida;
        if (bytesPdf is <= 0 or > MaximoBytesPdfSubida ||
            BinaryPrimitives.ReadInt32LittleEndian(resultado[bytesPdf..]) != bytesPdf ||
            !resultado[..bytesPdf].StartsWith(CabeceraPdf))
            throw new InvalidDataException("El proceso no devolvió un PDF completo.");
        // El hijo solo lo dice de una entrada única: en una unión, la respuesta no cuadra con lo pedido.
        if (cantidad > 1 && firmas.Contains(FirmaEnArchivoSubido.ConFirmaQueSeConserva))
            throw new InvalidDataException("Respuesta no válida.");
        return new PdfCombinado(resultado[..bytesPdf].ToArray(), firmas);
    }
}
