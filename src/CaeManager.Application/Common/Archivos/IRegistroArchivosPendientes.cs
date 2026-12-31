using CaeManager.Domain.Archivos;

namespace CaeManager.Application.Common.Archivos;

/// <summary>Las filas de <see cref="ArchivoPendienteDeReferencia"/> del Tenant activo.</summary>
public interface IRegistroArchivosPendientes
{
    /// <summary>
    /// Apunta la clave con la hora de la base. Repetirla no falla ni cambia la hora: un reintento de la conexión puede
    /// llegar después de haberse confirmado.
    /// </summary>
    Task ApuntarAsync(Guid tenantId, string clave, CancellationToken cancellationToken);

    /// <summary>Excluye nuevos guardados hasta terminar la transacción. Devuelve si sigue pendiente.</summary>
    Task<bool> ReservarParaPurgaAsync(Guid tenantId, string clave, CancellationToken cancellationToken);
}

/// <summary>El borrado físico solo puede ocurrir dentro del bloqueo, después de confirmar la purga.</summary>
public interface IBorradoArchivoPurga
{
    /// <summary>Vincula el Documento al apunte exacto en la transacción que lo anonimiza.</summary>
    Task<Guid> VincularAsync(Guid tenantId, Guid solicitudId, Guid documentoId, string clave,
        int candidatos, int conArchivo, CancellationToken cancellationToken);

    Task<IReadOnlyList<ArchivoPurgaRegistrado>> LeerLoteAsync(
        Guid tenantId, Guid solicitudId, CancellationToken cancellationToken);

    /// <returns>Falso si se ha tomado el apunte o hay una referencia, incluso en la papelera.</returns>
    Task<bool> BorrarSiLibreAsync(Guid tenantId, Guid solicitudId, Guid apunteId, string clave,
        Func<CancellationToken, Task> borrar, CancellationToken cancellationToken);
}

public sealed record ArchivoPurgaRegistrado(Guid DocumentoId, Guid ApunteId, string? Clave, int Candidatos);
