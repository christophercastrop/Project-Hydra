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
    /// Ejecuta <paramref name="lectura"/> en una instantánea de lectura: una transacción de solo lectura REPEATABLE READ que se
    /// abre antes de la primera consulta y se confirma al terminar, de modo que todas las consultas de <paramref name="lectura"/>
    /// ven el mismo estado confirmado (el mismo patrón que <c>IComunicacionesQueryContext.EnInstantaneaDeLecturaAsync</c>). Las
    /// consultas deben hacerse a través de este contexto o de otro que comparta el mismo <c>DbContext</c> y su conexión
    /// (<c>IEvidenciasInboundQueryContext</c>). Puede ejecutarse más de una vez si la estrategia de reintentos lo repite, así
    /// que no debe tener efectos fuera de la lectura.
    ///
    /// <para>
    /// Si ya hay una transacción abierta en el contexto (ambiente), se ejecuta dentro de ella sin abrir otra: la instantánea es
    /// entonces la de esa transacción, y solo es estricta si ya era REPEATABLE READ o superior.
    /// </para>
    /// </summary>
    Task<T> EnInstantaneaDeLecturaAsync<T>(Func<CancellationToken, Task<T>> lectura, CancellationToken cancellationToken = default);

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
