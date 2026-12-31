using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ContarAsignacionesPendientes;
using CaeManager.Application.Plataforma;
using Microsoft.Extensions.Logging;

namespace CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratosAcceso;

/// <summary>Reparte el contador del menú solo entre los contratos de la página. Nunca consulta datos individuales.</summary>
public sealed class RecuentoAsignacionesPagina(
    ITenantActual tenantActual, ISesionPrivilegiadaActual sesionPrivilegiada, IActorAuditoria actorAuditoria,
    IContadorAsignacionesPendientesTce contador, ILogger<RecuentoAsignacionesPagina> logger)
{
    internal async Task<IReadOnlyDictionary<Guid, int>?> LeerAsync(
        IContratosAccesoQueryContext contexto, IAlcanceDatosService alcance, IAutorizacionInbound autorizacion,
        Guid[] pagina, CancellationToken cancellationToken)
    {
        try
        {
            using var tope = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            tope.CancelAfter(TimeSpan.FromSeconds(10));
            var visibles = await ContarAsignacionesPendientesQueryHandler.ContratosContablesAsync(
                contexto, alcance, autorizacion, tenantActual, sesionPrivilegiada, actorAuditoria, tope.Token);
            return visibles is null ? null
                : await contador.ContarPorContratoAsync(visibles.Where(id => pagina.Contains(id)), tope.Token);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("No se pudo leer el aviso de asignaciones por decidir. {Diagnostico}",
                DiagnosticoExcepcion.Describir(ex));
            return null;
        }
    }
}
