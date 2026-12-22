namespace CaeManager.Domain.Integraciones;

public interface IConexionIntegracionRepository
{
    Task<ConexionIntegracion?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Como <see cref="ObtenerPorIdAsync"/>, pero con los valores de la base aunque el contexto (uno por circuito en
    /// Blazor Server) ya tuviera rastreada la instancia: la relee, y su versión pasa a ser la leída. Es la lectura de quien
    /// decide dentro de <c>ICerrojoVerificacionBuzon</c> (Desconectar, Reactivar y la verificación de identidad): la
    /// instancia cargada antes de tomar el cerrojo puede estar obsoleta, y EF no comprueba la versión de una entidad que
    /// no cambia. null si la conexión ya no existe.
    /// </summary>
    Task<ConexionIntegracion?> ObtenerActualPorIdAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Puerta de toda llamada a Graph que lee o envía con la conexión: relee de la base su estado y su verificación
    /// (<see cref="ConexionIntegracion.EsOperativaVerificada"/>), sin fiarse de la instancia cargada antes, que otro
    /// proceso puede haber dejado obsoleta (ConError, desconectada, otra verificación). false si no existe.
    /// </summary>
    Task<bool> SigueOperativaVerificadaAsync(Guid id, DateTime ahoraUtc, CancellationToken cancellationToken = default);

    /// <summary>
    /// De quién es el buzón o la línea según lo guardado, sin fiarse de la instancia cargada: es lo que decide quién puede
    /// enviar por él. null si la conexión no existe.
    /// </summary>
    Task<AnclaGuardadaConexion?> ObtenerAnclaGuardadaAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Las conexiones del Tenant actual (filtro de Tenant y RLS) con una
    /// <see cref="ConexionIntegracion.MarcaHuecoPorRegistrarDesdeUtc"/> puesta, para que el ciclo diario las repare.
    /// </summary>
    Task<IReadOnlyList<Guid>> ObtenerIdsConMarcaHuecoPorRegistrarAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Las conexiones Habilitadas de Microsoft 365 del Tenant actual (filtro de Tenant y RLS) con
    /// <see cref="ConexionIntegracion.HuecoPendienteDesdeUtc"/> puesta: las candidatas a la recuperación del hueco, que
    /// vuelve a comprobar cada una antes de llamar a Graph.
    /// </summary>
    Task<IReadOnlyList<Guid>> ObtenerIdsConHuecoPendienteAsync(CancellationToken cancellationToken = default);

    void Agregar(ConexionIntegracion conexion);
}

/// <summary>
/// El Cliente empresarial al que está dedicada una conexión (null: general del Tenant) y el usuario dueño si es un buzón
/// personal, tal como están guardados.
/// </summary>
public sealed record AnclaGuardadaConexion(Guid? ClienteEmpresarialId, Guid? GestorPropietarioId);
