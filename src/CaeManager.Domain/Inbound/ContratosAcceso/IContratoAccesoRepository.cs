namespace CaeManager.Domain.Inbound.ContratosAcceso;

public interface IContratoAccesoRepository
{
    /// <summary>Serializa la transición con las entradas y la baja del Centro hasta confirmar la transacción.</summary>
    Task BloquearVigenciaDelCentroAsync(Guid centroId, CancellationToken ct);

    Task<ContratoAcceso?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Relee con seguimiento antes de validar la versión vista, incluso dentro de la transacción del comando.
    /// El contexto puede seguir una versión anterior tras confirmar otro comando.
    /// Rechaza los cambios pendientes del contrato o sus participaciones para no perderlos.
    /// </summary>
    Task<ContratoAcceso?> ReleerPorIdAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>Como <see cref="ReleerPorIdAsync"/>, con las participaciones actuales para comprobar sus invariantes.</summary>
    Task<ContratoAcceso?> ReleerConParticipacionesPorIdAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// El contrato, leído después de bloquear su fila con FOR SHARE dentro de la transacción del Command. Es para los
    /// escritores que exigen el contrato abierto y escriben en otra entidad («No aplica», ajustes de requisito y
    /// Actividades): cualquier UPDATE de la fila del contrato (finalizar, cancelar, eliminar, rechazar o cambiar su fin)
    /// espera a que el escritor confirme, y un cierre en curso hace esperar al escritor, que después lee el contrato ya
    /// cerrado y lo rechaza. No cambia la Version del contrato. Sin una transacción abierta lanza, porque el bloqueo se
    /// soltaría al terminar la orden.
    /// </summary>
    Task<ContratoAcceso?> ObtenerBloqueandoCierreAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>Comprueba la asignación del Trabajador y la bloquea frente a retirada o rechazo hasta el fin de la transacción.</summary>
    Task<bool> ComprobarAsignacionBloqueandoRetiradaAsync(Guid contratoId, Guid trabajadorId, CancellationToken cancellationToken = default);

    Task<ContratoAcceso?> ObtenerConParticipacionesPorIdAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Las filas abiertas de un contrato general, una por Empresa contratista, releídas con seguimiento y con sus participaciones.
    /// Se llama con la vigencia del Centro bloqueada (<see cref="BloquearVigenciaDelCentroAsync"/>), que serializa las altas en el
    /// contrato general con los cambios de sus fechas y condiciones. <paramref name="excepto"/> es la fila que ya se está editando.
    /// </summary>
    Task<IReadOnlyList<ContratoAcceso>> ReleerAbiertosDelGeneralAsync(
        Guid contratoGeneralId, Guid? excepto = null, CancellationToken cancellationToken = default);

    void Agregar(ContratoAcceso contrato);
}
