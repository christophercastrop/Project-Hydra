using CaeManager.Application.Common;
using CaeManager.Domain.Common;
using CaeManager.Domain.Plantillas;
using CaeManager.Infrastructure.HerramientasPdf;

namespace CaeManager.Infrastructure.Plantillas;

/// <summary><see cref="IMedidorPaginasPdf"/> del proceso web: abre en el proceso aparte, con <see cref="PdfSharpMedidorPaginas"/>.</summary>
public sealed class MedidorPaginasPdfEnProcesoAparte(LectorPdfEnProcesoAparte lector) : IMedidorPaginasPdf
{
    public Task<Result<IReadOnlyList<TamanoPaginaPdf>>> MedirAsync(byte[] contenidoPdf, CancellationToken cancellationToken = default) =>
        lector.AbrirPlantillaAsync([contenidoPdf], ProtocoloProcesoHerramientasPdf.OperacionMedirPaginas,
            ProtocoloPlantillaPdf.MaximoBytesMedidas, ProtocoloPlantillaPdf.LeerMedidas, "medir las páginas de un PDF", cancellationToken);
}

/// <summary><see cref="IExtractorCamposAcroFormService"/> del proceso web: lee en el proceso aparte, con <see cref="ExtractorCamposAcroFormService"/>.</summary>
public sealed class ExtractorCamposAcroFormEnProcesoAparte(LectorPdfEnProcesoAparte lector) : IExtractorCamposAcroFormService
{
    public Task<Result<IReadOnlyList<CampoAcroFormDetectado>>> ExtraerAsync(byte[] pdfOriginal, CancellationToken cancellationToken = default) =>
        lector.AbrirPlantillaAsync([pdfOriginal], ProtocoloProcesoHerramientasPdf.OperacionLeerCampos,
            ProtocoloPlantillaPdf.MaximoBytesCampos, ProtocoloPlantillaPdf.LeerCampos, "leer los campos de una plantilla", cancellationToken);
}

/// <summary><see cref="IRellenadorPlantillaPdfService"/> del proceso web: rellena en el proceso aparte, con <see cref="RellenadorPlantillaPdfService"/>.</summary>
public sealed class RellenadorPlantillaPdfEnProcesoAparte(LectorPdfEnProcesoAparte lector) : IRellenadorPlantillaPdfService
{
    public Task<Result<ResultadoRellenoPlantilla>> RellenarAsync(byte[] pdfOriginal, FormatoOrigenPlantilla formato,
        IReadOnlyList<ElementoRellenoPlantilla> elementos, CancellationToken cancellationToken = default) =>
        lector.AbrirPlantillaAsync([pdfOriginal, ProtocoloPlantillaPdf.ParametrosRelleno(formato, elementos)],
            ProtocoloProcesoHerramientasPdf.OperacionRellenar, ProtocoloPlantillaPdf.MaximoBytesRelleno,
            ProtocoloPlantillaPdf.LeerRelleno, "rellenar una plantilla", cancellationToken);
}
