namespace CaeManager.Domain.Documentos;

/// <summary>
/// Para quién se hizo un documento específico de Inbound (CA-15 y CA-17): un Tenant TCE o, si lleva
/// <see cref="CentroId"/>, uno de sus Centros. Un documento general no tiene destinatario. Son identificadores de otro Tenant,
/// sin clave foránea, y no tienen que ver con el Cliente empresarial de Outbound, que es del propio Tenant.
/// </summary>
public sealed record DestinatarioDocumento
{
    public DestinatarioDocumento(Guid tenantTceId, Guid? centroId = null)
    {
        if (tenantTceId == Guid.Empty)
            throw new ArgumentException("El destinatario debe ser un Tenant TCE.", nameof(tenantTceId));
        if (centroId == Guid.Empty)
            throw new ArgumentException("El Centro del destinatario no puede estar vacío.", nameof(centroId));

        TenantTceId = tenantTceId;
        CentroId = centroId;
    }

    public Guid TenantTceId { get; }

    /// <summary>Null si vale para todos los Centros de ese Tenant TCE.</summary>
    public Guid? CentroId { get; }
}
