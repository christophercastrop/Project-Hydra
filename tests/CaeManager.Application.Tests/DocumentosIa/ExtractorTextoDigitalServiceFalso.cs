using CaeManager.Application.Common;
using CaeManager.Domain.Common;

namespace CaeManager.Application.Tests.DocumentosIa;

public class ExtractorTextoDigitalServiceFalso(Result<IReadOnlyList<string>> resultado) : IExtractorTextoDigitalService
{
    public int Lecturas { get; private set; }

    public Task<Result<IReadOnlyList<string>>> ExtraerTextoPorPaginaAsync(byte[] contenidoPdf, CancellationToken cancellationToken = default)
    {
        Lecturas++;
        return Task.FromResult(resultado);
    }
}
