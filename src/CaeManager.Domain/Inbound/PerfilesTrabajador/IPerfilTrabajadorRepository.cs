namespace CaeManager.Domain.Inbound.PerfilesTrabajador;

public record DeclaracionPerfilTrabajador(DateOnly VigenteDesde, string CodigoPuesto,
    string[] CodigosActividades, string[] CodigosRiesgos, Guid Version);

public interface IPerfilTrabajadorRepository
{
    Task<IReadOnlyList<DeclaracionPerfilTrabajador>> ObtenerDosUltimasAsync(Guid trabajadorId, CancellationToken cancellationToken);

    Task<bool> ExisteTrabajadorDelTenantAsync(Guid trabajadorId, CancellationToken cancellationToken);
    Task<bool> ActividadesActivasAsync(IReadOnlyList<string> codigosActividades, CancellationToken cancellationToken);
    Task<bool> RiesgosActivosAsync(IReadOnlyList<string> codigosRiesgos, CancellationToken cancellationToken);

    /// <summary>
    /// Serializa las declaraciones por Tenant propietario y Trabajador. Después del cerrojo, bloquea y revalida al
    /// Trabajador antes de acceder a sus versiones, en el mismo orden que la purga. Devuelve el día de la base después
    /// del bloqueo, o nulo si el Trabajador no está disponible. Solo vale dentro de una transacción.
    /// </summary>
    Task<DateOnly?> BloquearYObtenerHoyAsync(Guid trabajadorId, CancellationToken cancellationToken);

    /// <summary>Comprueba en la base si un intento previo confirmó exactamente esta versión del Perfil del Trabajador.</summary>
    Task<bool> CoincideVersionGuardadaAsync(PerfilTrabajador esperada, CancellationToken cancellationToken);

    /// <summary>La última versión del perfil del Trabajador (la de inicio más reciente, que puede ser la de mañana), o nulo.</summary>
    Task<PerfilTrabajador?> ObtenerUltimaAsync(Guid trabajadorId, CancellationToken cancellationToken);

    void Agregar(PerfilTrabajador perfil);
}
