using System.Text;
using CaeManager.Application.Common;
using CaeManager.Domain.Common;

namespace CaeManager.Application.Tests.Documentos;

/// <summary>Fake en memoria — nunca invoca PdfSharp de verdad, solo produce bytes distintos de la entrada para que el handler tenga algo que hashear/guardar.</summary>
public class EstampadoFirmaEnCampoPdfServiceFalso : IEstampadoFirmaEnCampoPdfService
{
    public byte[]? UltimoFirmaPng { get; private set; }
    public byte[]? UltimoSelloPng { get; private set; }

    /// <summary>Si está, se responde esto en vez de estampar.</summary>
    public Func<Result<byte[]>>? Responder { get; set; }

    public Task<Result<byte[]>> EstamparAsync(byte[] pdfOriginal, byte[] firmaPng, byte[]? selloPng, string firmanteNombre, string firmanteRol,
        DateTime firmadoEnUtc, string? ubicacion, CancellationToken cancellationToken = default)
    {
        if (Responder is not null)
            return Task.FromResult(Responder());

        UltimoFirmaPng = firmaPng;
        UltimoSelloPng = selloPng;
        return Task.FromResult(Result.Exito<byte[]>([.. pdfOriginal, .. Encoding.UTF8.GetBytes($"|firmado:{firmanteNombre}:{firmadoEnUtc:O}")]));
    }
}
