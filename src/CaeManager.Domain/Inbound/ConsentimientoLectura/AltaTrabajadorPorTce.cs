using CaeManager.Domain.Common;

namespace CaeManager.Domain.Inbound.ConsentimientoLectura;

/// <summary>
/// Qué Tenant TCE dio de alta a un Trabajador del Tenant TEC, y por qué contrato de acceso (Chris, 2026-12-24, R2). Es del
/// Tenant TEC, como el Trabajador. Demuestra la relación del Tenant TCE con un Trabajador que aún no tuvo ninguna asignación
/// suya; desde la primera, manda la asignación (R3).
/// <para>
/// Solo la escribe <c>app_inbound_tce_alta_trabajador</c>: el runtime solo tiene SELECT. No cambia. Sin usuario: ninguna
/// persona del Tenant TCE se identifica ante el Tenant TEC (P-4). <see cref="TenantTceId"/> y <see cref="ContratoAccesoId"/>
/// son de otro Tenant, sin FK posible.
/// </para>
/// </summary>
public class AltaTrabajadorPorTce : EntidadConTenant
{
    private AltaTrabajadorPorTce()
    {
    }

    /// <summary>El Trabajador dado de alta, de este Tenant.</summary>
    public Guid TrabajadorId { get; private set; }

    /// <summary>El Tenant TCE que lo dio de alta. Nunca el propio Tenant.</summary>
    public Guid TenantTceId { get; private set; }

    /// <summary>El contrato de acceso con el que se dio de alta, en el Tenant TCE.</summary>
    public Guid ContratoAccesoId { get; private set; }

    public DateTime CreadaEnUtc { get; private set; }
}
