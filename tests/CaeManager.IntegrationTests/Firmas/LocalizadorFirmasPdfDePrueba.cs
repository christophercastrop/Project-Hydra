using CaeManager.Domain.Common;
using CaeManager.Infrastructure.Firmas;
using Microsoft.Extensions.Logging.Abstractions;

namespace CaeManager.IntegrationTests.Firmas;

/// <summary>El motor de verdad en el proceso de los tests: aquí se prueba qué sitúa, no el aislamiento.</summary>
internal sealed class LocalizadorFirmasPdfDePrueba : ILocalizadorFirmasPdf
{
    public Task<Result<IReadOnlyList<FirmaSituadaPdf>>> LocalizarAsync(byte[] contenidoPdf, CancellationToken cancellationToken) =>
        Task.FromResult(new PdfSharpLocalizadorFirmas(NullLogger<PdfSharpLocalizadorFirmas>.Instance).Localizar(contenidoPdf));
}
