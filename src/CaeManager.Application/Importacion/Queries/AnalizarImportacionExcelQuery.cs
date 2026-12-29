using CaeManager.Application.Tenants.Encargo;
using MediatR;

namespace CaeManager.Application.Importacion.Queries;

[AreaDelEncargo("Importacion")]
public record AnalizarImportacionExcelQuery(byte[] ContenidoArchivo) : IRequest<PlanImportacionDto>, Common.ILecturaRegistradaEnSesionPrivilegiada;

public class AnalizarImportacionExcelQueryHandler(IExcelImportacionParser parser, RecorteDeAnalisisAlAmbito recorte, LimiteEmpresaPropiaEnElPlan limite)
    : IRequestHandler<AnalizarImportacionExcelQuery, PlanImportacionDto>
{
    public async Task<PlanImportacionDto> Handle(AnalizarImportacionExcelQuery request, CancellationToken cancellationToken)
    {
        using var stream = new MemoryStream(request.ContenidoArchivo);
        var recortado = await recorte.RecortarAsync(await parser.AnalizarAsync(stream, cancellationToken), cancellationToken);
        return await limite.AplicarAsync(recortado, cancellationToken);
    }
}
