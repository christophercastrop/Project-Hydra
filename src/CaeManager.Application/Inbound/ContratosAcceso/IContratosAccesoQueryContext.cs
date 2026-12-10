using CaeManager.Domain.Inbound.ContratosAcceso;

namespace CaeManager.Application.Inbound.ContratosAcceso;

public interface IContratosAccesoQueryContext
{
    IQueryable<ContratoAcceso> ContratosAcceso { get; }

    /// <summary>
    /// Asignaciones individuales confirmadas y vigentes del Tenant TEC indicado en contratos del Tenant TCE del contexto firmado.
    /// Solo contratos <c>Activo</c> y vigentes hoy, como en la aptitud: uno Finalizado no da acceso ningún día, tampoco el de
    /// su cierre real (migración <c>AlineaCierreRealLecturasInboundConAptitud</c>). Centro y Trabajador acotan la lectura
    /// cuando se conocen.
    /// </summary>
    Task<IReadOnlyList<AsignacionIndividualConfirmada>> ListarAsignacionesConfirmadasAsync(
        Guid tenantTecId, Guid? centroId, Guid? trabajadorId, CancellationToken cancellationToken);

    /// <summary>
    /// Actividades del catálogo base de cada contrato (Q-5), todas, también las cerradas y las anuladas, sin tracking. Las leen
    /// la aptitud Inbound, el informe de cumplimiento y «qué se le pedirá» de un contrato guardado, los tres vía
    /// <c>ValoradorRequisitoInbound.ExigidosAsync</c> (B-15b), que solo se queda con las que cuentan en la fecha de valoración
    /// (B15b-5).
    /// </summary>
    IQueryable<ActividadContrato> ActividadesContrato { get; }

    /// <summary>
    /// Riesgos del catálogo base de cada contrato (CA-4), sin tracking. La aptitud Inbound y el informe de cumplimiento, los dos
    /// vía <c>ValoradorRequisitoInbound.ExigidosAsync</c>, solo leen los Validados (B-15b).
    /// </summary>
    IQueryable<RiesgoContrato> RiesgosContrato { get; }
}

public sealed record AsignacionIndividualConfirmada(Guid TrabajadorId, Guid ContratoAccesoId, Guid CentroId);
