namespace CaeManager.Domain.Inbound.ContratosAcceso;

/// <summary>Decisión del Tenant propietario sobre los requisitos de una Participación anterior (IN-48).</summary>
public enum TratamientoRequisitosReingreso
{
    Conservar = 1,
    Rechazar = 2,
    Limpiar = 3
}
