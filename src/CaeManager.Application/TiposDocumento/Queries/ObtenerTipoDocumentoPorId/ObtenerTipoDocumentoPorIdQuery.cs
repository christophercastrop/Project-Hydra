using CaeManager.Application.Common;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tenants;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Trabajadores;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.TiposDocumento.Queries.ObtenerTipoDocumentoPorId;

[AreaDelEncargo("TiposDocumento")]
public record ObtenerTipoDocumentoPorIdQuery(Guid Id) : IRequest<TipoDocumentoDetalleDto?>;

public record TipoDocumentoDetalleDto(
    Guid Id,
    string Nombre,
    int? VigenciaMeses,
    bool AplicaVencimientoAutomatico,
    int Orden,
    AmbitoAplicacion AmbitoAplicacion,
    RequisitoDocumental Requerido,
    NaturalezaJuridica Naturaleza,
    string? Notas,
    string? Descripcion,
    string? CriteriosValidacion,
    string? SeSolicitaA,
    string? Observaciones,
    IReadOnlyList<Guid> CentroIds,
    IReadOnlyList<string> Aliases,
    IReadOnlyList<Guid> CentroIdsExcluidos,
    TiposContratacion TiposContratacionDeSerie = TiposContratacion.Todos,
    // Marca «solo conclusión de aptitud»: si la lleva, si el tipo la admite y si quien lee puede cambiarla. Lo último solo
    // decide cómo se pinta el control; quien autoriza es EstablecerSoloConclusionAptitudCommand.
    bool SoloConclusionAptitud = false,
    bool AdmiteSoloConclusionAptitud = false,
    bool PuedeCambiarSoloConclusionAptitud = false);

public class ObtenerTipoDocumentoPorIdQueryHandler(
    ITiposDocumentoQueryContext dbContext,
    IPoliticaNotaInterna politicaNotaInterna,
    ISesionPrivilegiadaActual sesionPrivilegiada,
    IActorAuditoria actorAuditoria,
    ITenantActual tenantActual,
    ICurrentUserService currentUserService,
    IAdministradorDelTenantPropietario administradorDelTenant)
    : IRequestHandler<ObtenerTipoDocumentoPorIdQuery, TipoDocumentoDetalleDto?>
{
    public async Task<TipoDocumentoDetalleDto?> Handle(ObtenerTipoDocumentoPorIdQuery request, CancellationToken cancellationToken)
    {
        var tipoDocumento = await dbContext.TiposDocumento
            .Where(t => t.Id == request.Id)
            .Select(t => new
            {
                t.Id,
                t.Nombre,
                t.VigenciaMeses,
                t.AplicaVencimientoAutomatico,
                t.Orden,
                t.AmbitoAplicacion,
                t.Requerido,
                t.Naturaleza,
                t.Notas,
                t.Descripcion,
                t.CriteriosValidacion,
                t.SeSolicitaA,
                t.Observaciones,
                t.TiposContratacionDeSerie,
                t.Sensibilidad,
                t.SoloConclusionAptitud
            })
            .FirstOrDefaultAsync(cancellationToken);

        if (tipoDocumento is null) return null;

        var centroIds = await dbContext.TiposDocumentoCentros
            .Where(tc => tc.TipoDocumentoId == request.Id && tc.Incluido)
            .Select(tc => tc.CentroId)
            .ToListAsync(cancellationToken);

        // Solo para calcular en el formulario el efecto real de marcar uno de estos
        // centros (EditarTipoDocumentoCommandHandler convierte la fila Incluido=false
        // en Incluido=true en vez de duplicarla) — el picker de centros nunca las
        // pinta como marcadas, exactamente igual que antes de este campo.
        var centroIdsExcluidos = await dbContext.TiposDocumentoCentros
            .Where(tc => tc.TipoDocumentoId == request.Id && !tc.Incluido)
            .Select(tc => tc.CentroId)
            .ToListAsync(cancellationToken);

        var aliases = await dbContext.TiposDocumentoAlias
            .Where(a => a.TipoDocumentoId == request.Id)
            .Select(a => a.Texto)
            .ToListAsync(cancellationToken);

        // Misma regla de lectura que las demás fichas 360: la nota no sale a quien no la ve (RLS solo filtra por Tenant).
        var notas = await politicaNotaInterna.PuedeLeerAsync(cancellationToken) ? tipoDocumento.Notas : null;

        var admiteSoloConclusion = TipoDocumento.AdmiteSoloConclusionAptitud(tipoDocumento.Sensibilidad, tipoDocumento.AmbitoAplicacion);
        var puedeCambiarSoloConclusion = admiteSoloConclusion && await AutoridadSoloConclusionAptitud.PuedeCambiarAsync(
            sesionPrivilegiada, actorAuditoria, tenantActual, currentUserService, administradorDelTenant, cancellationToken);

        return new TipoDocumentoDetalleDto(
            tipoDocumento.Id, tipoDocumento.Nombre, tipoDocumento.VigenciaMeses, tipoDocumento.AplicaVencimientoAutomatico,
            tipoDocumento.Orden, tipoDocumento.AmbitoAplicacion, tipoDocumento.Requerido, tipoDocumento.Naturaleza, notas, tipoDocumento.Descripcion,
            tipoDocumento.CriteriosValidacion, tipoDocumento.SeSolicitaA, tipoDocumento.Observaciones, centroIds, aliases, centroIdsExcluidos,
            tipoDocumento.TiposContratacionDeSerie, tipoDocumento.SoloConclusionAptitud, admiteSoloConclusion, puedeCambiarSoloConclusion);
    }
}
