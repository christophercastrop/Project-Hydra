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
