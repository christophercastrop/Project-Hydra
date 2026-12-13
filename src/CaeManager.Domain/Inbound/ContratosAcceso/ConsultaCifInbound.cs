using CaeManager.Domain.Common;

namespace CaeManager.Domain.Inbound.ContratosAcceso;

/// <summary>
/// Traza del cotejo de CIF del alta de una Empresa contratista (B-07, Q-2, cruce X-5). La escriben las funciones
/// de cotejo y de vínculo del contrato por CIF. El runtime solo puede leer la tabla. La purga diaria
/// <c>app_purgar_cotejos_cif_inbound()</c> borra las filas de ambos papeles con más de 12 meses.
/// <para>
/// Cada cotejo deja una fila <see cref="PapelConsultaCifInbound.Consultante"/> en el Tenant TCE que pregunta (su
/// Tenant propietario), con el Usuario que preguntó, el CIF tecleado y si hubo coincidencia; esas filas son también el
/// contador del límite de frecuencia. Solo si hay coincidencia (nunca para un DNI o NIE) deja además una fila
/// <see cref="PapelConsultaCifInbound.Consultado"/> en ese Tenant TEC, que es la traza en el Tenant TEC que pide el plan:
/// qué Tenant TCE cotejó su CIF y cuándo, sin el Usuario que lo hizo (ninguna columna identifica a una persona del
/// Tenant TCE ante el Tenant TEC). La RLS <c>aislamiento_tenant</c> hace que cada Tenant vea solo las suyas.
/// </para>
/// </summary>
public class ConsultaCifInbound : EntidadConTenant
{
    public const int LongitudMaximaCif = 20;

    private ConsultaCifInbound()
    {
    }

    /// <summary>Tenant TCE que hizo el cotejo. En una fila Consultante coincide con <see cref="EntidadConTenant.TenantId"/>.</summary>
    public Guid TenantConsultanteId { get; private set; }

    /// <summary>Usuario del Tenant TCE que cotejó. Solo en la fila Consultante; nulo en la del Tenant TEC.</summary>
    public Guid? UsuarioConsultanteId { get; private set; }

    /// <summary>Identificación fiscal cotejada, normalizada (solo [0-9A-Z]).</summary>
    public string Cif { get; private set; } = string.Empty;

    public PapelConsultaCifInbound Papel { get; private set; }

    /// <summary>Si el cotejo devolvió los datos de identificación de un Tenant TEC. Siempre cierto en una fila Consultado.</summary>
    public bool Encontrado { get; private set; }

    public DateTime OcurridoEnUtc { get; private set; }
}

/// <summary>De qué lado del cotejo de CIF es la fila de <see cref="ConsultaCifInbound"/>.</summary>
public enum PapelConsultaCifInbound
{
    /// <summary>Fila del Tenant TCE que preguntó.</summary>
    Consultante,

    /// <summary>Fila del Tenant TEC cuyo CIF se cotejó con coincidencia.</summary>
    Consultado,
}
