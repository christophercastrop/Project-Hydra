namespace CaeManager.Domain.Inbound.AccesoFisico;

public interface ICredencialAccesoRepository
{
    Task<CredencialAcceso?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// La credencial con ese id en el Tenant TCE actual, leída de la base sin seguimiento: la comprobación en portería (AF-05b) no
    /// debe recibir una copia rastreada por el contexto, que en un circuito largo seguiría Emitida después de que otra sesión la
    /// revoque. No sirve para modificarla.
    /// </summary>
    Task<CredencialAcceso?> ObtenerParaComprobarAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>La credencial Emitida de ese Trabajador de ese Tenant TEC en el Tenant TCE actual, si la hay.</summary>
    Task<CredencialAcceso?> ObtenerEmitidaDelTrabajadorAsync(
        Guid tenantOrigenId, Guid trabajadorOrigenId, CancellationToken cancellationToken = default);

    /// <summary>
    /// La serie más alta de las credenciales de ese Trabajador de ese Tenant TEC en el Tenant TCE actual, de cualquier estado; nula
    /// si no tuvo ninguna. La serie de la emisión siguiente (<see cref="CredencialAcceso.Emitir"/>).
    /// </summary>
    Task<int?> ObtenerUltimaSerieDelTrabajadorAsync(
        Guid tenantOrigenId, Guid trabajadorOrigenId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Las credenciales del Tenant TCE actual, de cualquier estado, de esos Trabajadores (por su <c>TrabajadorOrigenId</c>), leídas
    /// sin seguimiento. Solo para leer: la pantalla de credenciales de un contrato de acceso.
    /// </summary>
    Task<IReadOnlyList<CredencialAcceso>> ListarDeLosTrabajadoresAsync(
        IReadOnlyCollection<Guid> trabajadorOrigenIds, CancellationToken cancellationToken = default);

    void Agregar(CredencialAcceso credencial);
}
