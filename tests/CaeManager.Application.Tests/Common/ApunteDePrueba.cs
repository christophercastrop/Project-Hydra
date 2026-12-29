using CaeManager.Application.Common.Archivos;

namespace CaeManager.Application.Tests.Common;

/// <summary>Registro de archivos pendientes en memoria. <see cref="Fallo"/>, si se informa, impide apuntar.</summary>
public sealed class RegistroArchivosPendientesFalso : IRegistroArchivosPendientes
{
    public List<(Guid TenantId, string Clave)> Apuntadas { get; } = [];

    public Exception? Fallo { get; set; }

    public Task<bool> ReservarParaPurgaAsync(Guid tenantId, string clave, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task ApuntarAsync(Guid tenantId, string clave, CancellationToken cancellationToken)
    {
        if (Fallo is not null)
            throw Fallo;

        Apuntadas.Add((tenantId, clave));
        return Task.CompletedTask;
    }
}

public static class ApunteDePrueba
{
    /// <summary>El guardado real sobre <paramref name="almacen"/>, que pasa a guardar en la carpeta de un Tenant si no la tenía.</summary>
    public static GuardadoConApunte ConApunte(this FileStorageServiceFalso almacen, RegistroArchivosPendientesFalso? registro = null)
    {
        almacen.TenantId ??= Guid.NewGuid();
        return new GuardadoConApunte(almacen, new TenantActualFijoFalso(almacen.TenantId.Value), registro ?? new RegistroArchivosPendientesFalso());
    }
}
