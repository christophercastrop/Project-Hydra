namespace CaeManager.Domain.Common;

/// <summary>
/// Entidad con ciclo de vida de negocio: soft delete y timestamp de creación.
/// La auditoría detallada (quién/qué cambió) la captura el interceptor de
/// Infrastructure, no esta clase. Extiende <see cref="EntidadConTenant"/> —
/// todo agregado raíz de negocio pertenece a un tenant (ver
/// Project-Hydra-Negocio/tecnico/docs/MULTITENANCY.md).
/// </summary>
public abstract class EntidadBase : EntidadConTenant, IVersionable
{
    /// <summary>
    /// Token de concurrencia optimista. Dos usuarios editando el mismo
    /// registro se pisaban en silencio: el último en guardar ganaba y el
    /// primero no se enteraba de que su cambio había desaparecido — en un
    /// producto donde varios gestores CAE trabajan sobre la misma cartera, y
    /// donde un Documento mal sobrescrito es una vigencia mal calculada.
    ///
    /// Un <see cref="Guid"/> y no un <c>rowversion</c>/<c>xmin</c> nativo de
    /// PostgreSQL porque tenía que funcionar igual también en SQLite durante
    /// la migración de `ADR-003` (ya completada) — el valor lo renueva
    /// <c>ConcurrenciaOptimistaInterceptor</c> en cada modificación, no la
    /// base de datos.
    ///
    /// <c>private set</c> por el mismo motivo que <c>TenantId</c>: ningún
    /// Command lo toca.
    /// </summary>
    public Guid Version { get; private set; } = Guid.NewGuid();

    /// <summary>
    /// Para el agregado cuyo cambio vive en OTRA tabla (las filas de una unión): sin tocar la
    /// raíz, EF no emite su UPDATE, el token de concurrencia no entra en ningún WHERE y dos
    /// escrituras simultáneas no se ven. También para la operación que debe dejar el mismo efecto
    /// observable haya o no cambio real (<c>Centro.QuitarAnclaDeEntrada</c>, para no revelar si había
    /// un ancla cerrada). Lo llama un método de dominio con nombre propio, nunca un Command.
    /// </summary>
    protected void RenovarVersion() => Version = Guid.NewGuid();

    public DateTime CreadoEnUtc { get; protected set; } = DateTime.UtcNow;
    public bool EstaEliminado { get; private set; }
    public DateTime? EliminadoEnUtc { get; private set; }
    public Guid? EliminadoPorUsuarioId { get; private set; }

    /// <summary>
    /// Baja lógica genérica. Es virtual solo para que una entidad cuyo ciclo de vida gobierna su agregado pueda prohibirla
    /// (<c>ParticipacionContratoAcceso</c>, que sale del contrato por retirada o anulación); ninguna otra la sobrescribe.
    /// </summary>
    public virtual void MarcarComoEliminado(Guid usuarioId)
    {
        if (EstaEliminado) return;
        EstaEliminado = true;
        EliminadoEnUtc = DateTime.UtcNow;
        EliminadoPorUsuarioId = usuarioId;
    }

    public void Restaurar()
    {
        EstaEliminado = false;
        EliminadoEnUtc = null;
        EliminadoPorUsuarioId = null;
    }
}
