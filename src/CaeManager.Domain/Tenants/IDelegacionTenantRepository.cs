namespace CaeManager.Domain.Tenants;

public interface IDelegacionTenantRepository
{
    Task<DelegacionTenant?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Bloquea la fila de la delegación (<c>FOR UPDATE</c>) hasta el final de la transacción en curso
    /// y, si el contexto ya la rastreaba, relee esa instancia con el estado que la base tiene después
    /// de conseguir el bloqueo: lo que <see cref="ObtenerPorIdAsync"/> devuelva después ya no es lo
    /// leído antes. Así, dos comandos que llaman a este método antes de decidir por su estado
    /// (<see cref="DelegacionTenant.Activa"/>) sobre la misma delegación se ponen en fila: el segundo
    /// espera a que el primero confirme y decide con lo que este dejó escrito. Solo los que lo llaman
    /// (hoy, la reactivación y la revocación por el equipo del Operador CAE externo, que además lo
    /// toma antes de leer la operación y las carteras que cierra, para que el <c>FOR SHARE</c> del
    /// catálogo de incorporación la ordene, y abrir y cerrar el acceso de Soporte TALVEG, que lo toman
    /// antes de leer las filas que retiran): un comando que decide por el estado sin pasar por aquí lo lee sin
    /// esperar al bloqueo y puede decidir con un estado que otro ya está cambiando. Exige una transacción abierta; devuelve <c>false</c> si no consiguió la fila
    /// bloqueada, y quien llama falla cerrado.
    /// </summary>
    Task<bool> BloquearYReleerAsync(Guid id, CancellationToken cancellationToken = default);

    Task<bool> ExisteActivaAsync(Guid tenantConsultoraId, Guid tenantClienteId, CancellationToken cancellationToken = default);

    void Agregar(DelegacionTenant delegacion);
}
