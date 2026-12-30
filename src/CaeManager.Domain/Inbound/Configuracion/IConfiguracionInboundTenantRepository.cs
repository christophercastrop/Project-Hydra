namespace CaeManager.Domain.Inbound.Configuracion;

/// <summary>
/// La configuración de Inbound del Tenant activo (una por Tenant TCE), con seguimiento para cambiarla. Sin <c>Eliminar</c>: el
/// runtime no tiene DELETE sobre la tabla; sin fila valen los valores de <see cref="ConfiguracionInboundTenant.PorOmision"/>.
/// No carga el historial: los cambios nuevos se añaden al agregado y el historial completo se lee de su tabla.
/// </summary>
public interface IConfiguracionInboundTenantRepository
{
    Task<bool> CorrespondeAlContratoAsync(Guid propietario, Guid contratoId, Guid clienteEmpresarialId, CancellationToken ct);

    Task<ConfiguracionInboundTenant?> ObtenerAsync(CancellationToken cancellationToken = default);

    /// <summary>Da de alta la configuración tras su primer cambio (la de por omisión no se guarda).</summary>
    void Agregar(ConfiguracionInboundTenant configuracion);
}
