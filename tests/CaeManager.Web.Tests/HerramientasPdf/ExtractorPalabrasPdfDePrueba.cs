using CaeManager.Application.Trabajadores.Extraccion;
using CaeManager.Domain.Common;
using CaeManager.Infrastructure.DocumentosIa;
using Microsoft.Extensions.Logging.Abstractions;

namespace CaeManager.Web.Tests.HerramientasPdf;

/// <summary>El motor de verdad en el proceso de los tests: para probar qué lee, no el aislamiento.</summary>
internal sealed class ExtractorPalabrasPdfDePrueba : IExtractorPalabrasPdf
{
    public Task<Result<IReadOnlyList<PaginaPdf>>> ExtraerPalabrasAsync(byte[] contenidoPdf, long tamanoMaximoBytes, CancellationToken cancellationToken) =>
        Task.FromResult(new PdfPigExtractorPalabrasPdf(NullLogger<PdfPigExtractorPalabrasPdf>.Instance).ExtraerPalabras(contenidoPdf, tamanoMaximoBytes));
}
