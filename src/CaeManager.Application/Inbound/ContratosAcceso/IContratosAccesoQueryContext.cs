using CaeManager.Domain.Inbound.ContratosAcceso;

namespace CaeManager.Application.Inbound.ContratosAcceso;

public interface IContratosAccesoQueryContext
{
    IQueryable<ContratoAcceso> ContratosAcceso { get; }

    /// <summary>
    /// Actividades del catálogo base de cada contrato (Q-5), sin tracking. Las leen la aptitud Inbound y el informe de
    /// cumplimiento, los dos vía <c>ValoradorRequisitoInbound.ExigidosAsync</c> (B-15b).
    /// </summary>
    IQueryable<ActividadContrato> ActividadesContrato { get; }

    /// <summary>
    /// Riesgos del catálogo base de cada contrato (CA-4), sin tracking. La aptitud Inbound y el informe de cumplimiento, los dos
    /// vía <c>ValoradorRequisitoInbound.ExigidosAsync</c>, solo leen los Validados (B-15b).
    /// </summary>
    IQueryable<RiesgoContrato> RiesgosContrato { get; }
}
