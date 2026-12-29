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
    /// <returns>Falso si se ha tomado el apunte o hay una referencia, incluso en la papelera.</returns>
    Task<bool> BorrarSiLibreAsync(Guid tenantId, Guid solicitudId, string clave,
        Func<CancellationToken, Task> borrar, CancellationToken cancellationToken);
}
