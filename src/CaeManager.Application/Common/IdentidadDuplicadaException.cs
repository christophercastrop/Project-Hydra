using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Common;

/// <summary>Los índices únicos de identidad cuyo choque se traduce a <see cref="IdentidadDuplicadaException"/>.</summary>
public enum IdentidadUnica
{
    /// <summary><c>IX_Trabajadores_TenantId_Dni</c>.</summary>
    DocumentoTrabajador,

    /// <summary><c>IX_Vehiculos_TenantId_NumeroPlaca</c>.</summary>
    MatriculaVehiculo
}

/// <summary>
/// La base rechazó un guardado porque el documento de identidad de un Trabajador o la matrícula de un Vehículo ya
/// consta en el Tenant propietario, también en la papelera: dos altas a la vez, o una comprobación previa que ya no
/// vale. Cuando se lanza, los cambios pendientes del guardado ya se han descartado.
/// <para>
/// Es un <see cref="DbUpdateException"/> con la misma excepción interna que el choque original, para que quien ya
/// trata el SQLSTATE o el nombre de la restricción lo siga haciendo.
/// </para>
/// </summary>
public sealed class IdentidadDuplicadaException(IdentidadUnica identidad, DbUpdateException choque)
    : DbUpdateException("La identidad ya consta en el Tenant propietario.", choque.InnerException)
{
    public IdentidadUnica Identidad { get; } = identidad;
}
