using CaeManager.Application.Common;
using CaeManager.Infrastructure.HerramientasPdf;
using Microsoft.Extensions.Logging.Abstractions;
using PdfSharp.Pdf;

namespace CaeManager.Web.Tests;

// En bUnit la carga de archivos espera una respuesta inmediata. El adaptador y el protocolo
// se prueban con el proceso real, y las pantallas usan el mismo motor con entradas de prueba.
internal sealed class CombinadorPdfDePrueba : ICombinadorPdfSubida
{
    internal static ICombinadorPdfSubida Real() => new CombinadorPdfSubida(
        new OpcionesProcesoHerramientasPdf { RutaEnsamblado = Path.Combine(AppContext.BaseDirectory, "CaeManager.Web.dll") },
        new LimitadorProcesosAislados(1), new LanzadorProcesoAislado(NullLogger<LanzadorProcesoAislado>.Instance),
        NullLogger<CombinadorPdfSubida>.Instance);

    public async Task<byte[]> CombinarAsync(int cantidad, Func<int, CancellationToken, Task<byte[]>> obtenerPdf,
        bool exigirPaginas, Action<int?>? alCambiarOrigen, CancellationToken cancellationToken)
    {
        using var documento = new PdfDocument();
        for (var i = 0; i < cantidad; i++)
        {
            alCambiarOrigen?.Invoke(i);
            var pdf = await obtenerPdf(i, cancellationToken);
            if (PdfSharpUnidorPdf.IncorporarSubida(documento, pdf, exigirPaginas) != ProtocoloProcesoHerramientasPdf.Incorporado)
                throw new InvalidDataException();
        }

        alCambiarOrigen?.Invoke(null);
        using var salida = new MemoryStream();
        documento.Save(salida);
        return salida.ToArray();
    }
}
