using CaeManager.Application.Common;
using CaeManager.Application.Inbound.FormulariosCentro;
using CaeManager.Domain.Common;
using CaeManager.Domain.Plantillas;
using CaeManager.Infrastructure.HerramientasPdf;
using CaeManager.Infrastructure.Plantillas;

namespace CaeManager.Infrastructure.Inbound.FormulariosCentro;

/// <summary><see cref="ICompositorFormularioCentroPdf"/> del proceso web: compone en el proceso aparte, con <see cref="CompositorFormularioCentroPdf"/>.</summary>
public sealed class CompositorFormularioCentroEnProcesoAparte(LectorPdfEnProcesoAparte lector) : ICompositorFormularioCentroPdf
{
    public Task<Result<IReadOnlyList<ResultadoRellenoPlantilla>>> ComponerAsync(byte[] original, FormatoOrigenPlantilla formato,
        IReadOnlyList<IReadOnlyList<ElementoRellenoPlantilla>> copias, IReadOnlySet<Guid> abiertos,
        int? paginaTabla, int repeticiones, CancellationToken ct) =>
        lector.AbrirPlantillaAsync(
            [original, ProtocoloPlantillaPdf.ParametrosFormulario(new(formato, copias, abiertos, paginaTabla, repeticiones))],
            ProtocoloProcesoHerramientasPdf.OperacionComponerFormulario, ProtocoloPlantillaPdf.MaximoBytesPaginas,
            respuesta => ProtocoloPlantillaPdf.LeerFormularios(respuesta, copias.Count), "componer un formulario de Centro", ct);
}
