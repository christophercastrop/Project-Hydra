using CaeManager.Domain.Inbound.ContratosAcceso;

namespace CaeManager.Application.Inbound.ContratosAcceso;

public interface IContratosAccesoQueryContext
{
    /// <summary>Una exportación auditada no admite una transacción externa que pueda revertir la traza.</summary>
    bool HayTransaccionAbierta { get; }

    IQueryable<ContratoAcceso> ContratosAcceso { get; }

    /// <summary>Solo para la vista previa autorizada de retirada. La función comprueba el Tenant propietario
    /// firmado y coteja la empleadora por CIF en el Tenant de origen. No devuelve identidades a la ficha.</summary>
    Task<EfectoRetiradaParticipacionDto?> ContarEfectoRetiradaAsync(
        ContratoAcceso contrato, Guid participacionId, CancellationToken cancellationToken);

    /// <summary>
    /// Ids de los Centros del Tenant TCE del contexto que no están dados de baja, para componer en otra consulta del mismo
    /// contexto (<c>CentrosVigentes.Contains(c.CentroId)</c>). Tras la baja lógica de un Centro, sus contratos de acceso ya no
    /// permiten emitir ni regenerar la credencial (A-4, DECISION_LOG 2026-12-12; <c>SujetoAcreditable</c>).
    /// </summary>
    IQueryable<Guid> CentrosVigentes { get; }

    /// <summary>
    /// Asignaciones individuales confirmadas y vigentes del Tenant TEC indicado en contratos del Tenant TCE del contexto firmado.
    /// Solo contratos <c>Activo</c> y vigentes hoy, como en la aptitud: uno Finalizado no da acceso ningún día, tampoco el de
    /// su cierre real (migración <c>AlineaCierreRealLecturasInboundConAptitud</c>). Centro y Trabajador acotan la lectura
    /// cuando se conocen. Desde la baja de la Empresa contratista, o de una de las que la subcontratan, su
    /// contrato no aporta ninguna. Siguen confirmadas y ocupando cupo: solo para contarlas se pide <paramref name="conEmpresaDeBaja"/>, que
    /// nunca sirve para decidir un acceso. El cotejo de lectura conserva también la denegación de una credencial Emitida sin ficha vigente.
    /// Para decidir qué contratos sostienen el carné se usa siempre la lectura sin cotejo. Se indica una evidencia al guardar la credencial o registrar una entrada,
    /// para cotejar esa misma evidencia bajo bloqueo dentro de la transacción de escritura.
    /// </summary>
    Task<IReadOnlyList<AsignacionIndividualConfirmada>> ListarAsignacionesConfirmadasAsync(
        Guid tenantTecId, Guid? centroId, Guid? trabajadorId, CancellationToken cancellationToken,
        bool cotejarIdentidad = false, Guid? evidenciaParaEmitir = null, Guid[]? contratosVisibles = null,
        bool conEmpresaDeBaja = false);

    /// <summary>Solo para lectura. Cada filtro conserva sus propios contratos visibles y el Tenant de origen.
    /// El cupo incluye Empresas de baja y nunca sirve para evaluar el acceso.</summary>
    Task<IReadOnlyList<AsignacionIndividualConfirmada>> ListarConfirmadasPorLoteAsync(
        IReadOnlyList<FiltroAsignacionesConfirmadas> filtros, CancellationToken cancellationToken,
        bool cotejarIdentidad = false, bool conEmpresaDeBaja = false);

    /// <summary>
    /// Ejecuta <paramref name="lectura"/> en una instantánea de lectura: una transacción de solo lectura REPEATABLE READ que se
    /// abre antes de la primera consulta y se confirma al terminar, de modo que todas las consultas de <paramref name="lectura"/>
    /// ven el mismo estado confirmado (el mismo patrón que <c>IComunicacionesQueryContext.EnInstantaneaDeLecturaAsync</c>). Las
    /// consultas deben hacerse a través de este contexto o de otro que comparta el mismo <c>DbContext</c> y su conexión
    /// (<c>IEvidenciasInboundQueryContext</c>). Puede ejecutarse más de una vez si la estrategia de reintentos lo repite, así
    /// que no debe tener efectos fuera de la lectura.
    ///
    /// <para>
    /// Si ya hay una transacción abierta en el contexto (ambiente) en REPEATABLE READ o SERIALIZABLE, se ejecuta dentro de ella
    /// sin abrir otra y comparte su foto (una instantánea anidada en otra). Con un aislamiento menor, o con un
    /// <c>System.Transactions.TransactionScope</c> ambiente, falla cerrado con <see cref="InvalidOperationException"/>: no hay
    /// una sola foto que garantizar (revisión Codex, ronda 2 de la #447). Comunicaciones conserva su variante, que acepta la
    /// transacción ambiente tal como esté.
    /// </para>
    ///
    /// <para>
    /// Cada intento de la estrategia de reintentos vuelve a ejecutar <paramref name="lectura"/> entera: lo que dependa de
    /// estado memoizado fuera de la base (el alcance de la Asignación de Cartera) tiene que descartarlo al empezar, como hace
    /// <c>SujetoAcreditable.AccionesAsync</c> con <c>IInvalidadorAlcance</c>.
    /// </para>
    /// </summary>
    Task<T> EnInstantaneaDeLecturaAsync<T>(Func<CancellationToken, Task<T>> lectura, CancellationToken cancellationToken = default);

    /// <summary>
    /// Actividades del catálogo base de cada contrato (Q-5), todas, también las cerradas y las anuladas, sin tracking. Las leen
    /// la aptitud Inbound, el informe de cumplimiento y «qué se le pedirá» de un contrato guardado, los tres vía
    /// <c>ValoradorRequisitoInbound.ExigidosAsync</c> (B-15b), que solo se queda con las que cuentan en la fecha de valoración
    /// (B15b-5). También las leen los ajustes de requisito y el «No aplica» (<c>PlantillasQueAlcanzanContrato.FiltrarAsync</c>) y
    /// el recuento de contratos por plantilla (<c>PlantillasQueAlcanzanContrato.PorContratoAsync</c>), que descartan solo la
    /// anulada y cuentan las demás en cualquier fecha.
    /// </summary>
    IQueryable<ActividadContrato> ActividadesContrato { get; }

    /// <summary>
    /// Riesgos del catálogo base de cada contrato (CA-4), sin tracking. La aptitud Inbound y el informe de cumplimiento, los dos
    /// vía <c>ValoradorRequisitoInbound.ExigidosAsync</c>, solo leen los Validados (B-15b); también
    /// <c>PlantillasQueAlcanzanContrato.FiltrarAsync</c> y <c>PlantillasQueAlcanzanContrato.PorContratoAsync</c>.
    /// </summary>
    IQueryable<RiesgoContrato> RiesgosContrato { get; }
}

public sealed record FiltroAsignacionesConfirmadas(
    Guid TenantTecId, Guid? CentroId, Guid? TrabajadorId, Guid[] ContratosVisibles);

public sealed record AsignacionIndividualConfirmada(
    Guid TrabajadorId, Guid ContratoAccesoId, Guid CentroId, bool RequiereReemision = false, bool FaltaValidarDocumento = false)
{
    /// <summary>Origen de la fila en la consulta conjunta. En la individual lo indica el llamador.</summary>
    public Guid? TenantTecDelLote { get; init; }
}

/// <summary>De quienes pierden esta vía de entrada hoy, cuántos tienen una entrada abierta por este contrato.</summary>
public sealed record EfectoRetiradaParticipacionDto(int SinAcceso, int Dentro);
