using CaeManager.Application.Common;
using CaeManager.Domain.Common;
using CaeManager.Infrastructure.HerramientasPdf;

namespace CaeManager.Infrastructure.Firmas;

/// <summary><see cref="IEstampadoFirmaEnCampoPdfService"/> del proceso web: estampa en el proceso aparte, con <see cref="EstampadoFirmaEnCampoPdfService"/>.</summary>
public sealed class EstampadoFirmaEnCampoEnProcesoAparte(LectorPdfEnProcesoAparte lector) : IEstampadoFirmaEnCampoPdfService
{
    public Task<Result<byte[]>> EstamparAsync(byte[] pdfOriginal, byte[] firmaPng, byte[]? selloPng, string firmanteNombre, string firmanteRol,
        DateTime firmadoEnUtc, string? ubicacion, CancellationToken cancellationToken = default)
    {
        var maximo = ProtocoloPlantillaPdf.MaximoBytesFirmado(pdfOriginal.Length);
        return lector.AbrirPlantillaAsync(
            [pdfOriginal, ProtocoloPlantillaPdf.ParametrosFirma(new(firmaPng, selloPng, firmanteNombre, firmanteRol, firmadoEnUtc, ubicacion))],
            ProtocoloProcesoHerramientasPdf.OperacionEstamparFirma, maximo,
            respuesta => ProtocoloPlantillaPdf.LeerFirmado(respuesta, maximo), "estampar una firma en campo", cancellationToken);
    }
}
