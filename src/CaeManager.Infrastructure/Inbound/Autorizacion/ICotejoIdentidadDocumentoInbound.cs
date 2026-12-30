using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Infrastructure.Persistence;

namespace CaeManager.Infrastructure.Inbound.Autorizacion;

/// <summary>Solo para la serialización del veredicto, con el Documento original bloqueado.</summary>
internal interface ICotejoIdentidadDocumentoInbound
{
    Task<bool> CoincideIdentidadBajoBloqueoAsync(CaeManagerDbContext contextoVeredicto, Guid tenantOrigen,
        Guid contratoId, Guid documentoId, Guid trabajadorId, NumeroIdentidadVisto vista, CancellationToken dentro);
}
