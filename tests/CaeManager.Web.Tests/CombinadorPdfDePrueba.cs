using CaeManager.Application.Common;
using CaeManager.Infrastructure.HerramientasPdf;
using Microsoft.Extensions.Logging.Abstractions;
using PdfSharp.Pdf;

namespace CaeManager.Web.Tests;

// En bUnit la carga de archivos espera una respuesta inmediata. El adaptador y el protocolo
// se prueban con el proceso real, y las pantallas usan el mismo motor con entradas de prueba.
internal sealed class CombinadorPdfDePrueba : ICombinadorPdfSubida
{
    internal static ICombinadorPdfSubida Real(LimitadorProcesosAislados? turnos = null) => new CombinadorPdfSubida(
        new OpcionesProcesoHerramientasPdf { RutaEnsamblado = Path.Combine(AppContext.BaseDirectory, "CaeManager.Web.dll") },
        turnos ?? new LimitadorProcesosAislados(1), new LanzadorProcesoAislado(NullLogger<LanzadorProcesoAislado>.Instance),
        NullLogger<CombinadorPdfSubida>.Instance);

    public async Task<PdfCombinado> CombinarAsync(int cantidad, long bytesEntrada, Func<int, CancellationToken, Task<byte[]>> obtenerPdf,
        bool exigirPaginas, Action<int?>? alCambiarOrigen, CancellationToken cancellationToken)
    {
        using var documento = new PdfDocument();
        var firmas = new List<FirmaEnArchivoSubido>();
        int? origen = null;
        try
        {
            for (var i = 0; i < cantidad; i++)
            {
                origen = i;
                var pdf = await obtenerPdf(i, cancellationToken);
                var estado = PdfSharpUnidorPdf.IncorporarSubida(documento, pdf, exigirPaginas, esLaUnica: cantidad == 1);
                if (estado == ProtocoloProcesoHerramientasPdf.FaltanPaginas)
                    throw new PdfConPaginasPerdidasException(i);
                firmas.Add(ProtocoloProcesoHerramientasPdf.FirmaDeEntradaIncorporada(estado) ?? throw new InvalidDataException());
            }
            origen = null;
        }
        catch (PdfSharp.Pdf.IO.PdfReaderException ex)
        {
            throw new InvalidDataException("No se pudo procesar el PDF.", ex);
        }
        finally
        {
            if (!cancellationToken.IsCancellationRequested)
                alCambiarOrigen?.Invoke(origen);
        }

        using var salida = new MemoryStream();
        documento.Save(salida);
        return new PdfCombinado(salida.ToArray(), firmas);
    }
}
