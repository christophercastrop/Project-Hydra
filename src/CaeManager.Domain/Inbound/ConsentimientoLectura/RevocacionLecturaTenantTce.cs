using CaeManager.Domain.Common;

namespace CaeManager.Domain.Inbound.ConsentimientoLectura;

/// <summary>
/// Revocación de la lectura documental para un Tenant TCE (CA-22, D-5; B-09a). La decide siempre el Tenant TEC, su Tenant
/// propietario; el Tenant TCE nunca la ve (RLS). Mientras esté vigente, ese Tenant TCE no lee aunque el
/// <see cref="ConsentimientoLecturaDocumental"/> siga sin revocar. No se liga a una fila de consentimiento, así que sobrevive
/// a una revocación global seguida de un consentimiento nuevo (Chris, 2026-12-02). <see cref="TenantTceId"/> es de otro
/// Tenant: sin FK posible.
/// <para>
/// Solo añade: la única transición es <see cref="Restablecer"/>, una vez; revocar de nuevo es otra fila. Un índice único
/// filtrado (una vigente por par) y un disparador lo repiten en la base.
/// </para>
/// </summary>
public class RevocacionLecturaTenantTce : EntidadConTenant
{
    /// <summary>El Tenant TCE que deja de leer. Nunca el propio Tenant.</summary>
    public Guid TenantTceId { get; private set; }

    /// <summary>Quien revocó: el actor real, Guid suelto hacia <c>ApplicationUser</c>.</summary>
    public Guid RevocadaPorUsuarioId { get; private set; }

    public DateTime RevocadaEnUtc { get; private set; }

    /// <summary>Quien la restableció. Se escribe una sola vez, junto con <see cref="RestablecidaEnUtc"/>.</summary>
    public Guid? RestablecidaPorUsuarioId { get; private set; }

    public DateTime? RestablecidaEnUtc { get; private set; }

    public bool EstaVigente => RestablecidaEnUtc is null;

    private RevocacionLecturaTenantTce()
    {
        // Requerido por EF Core.
    }

    /// <summary>
    /// Revoca la lectura de un Tenant TCE. Que no sea el propio Tenant no se puede comprobar aquí (el interceptor sella
    /// <see cref="EntidadConTenant.TenantId"/> al guardar): lo repite el CHECK <c>CK_RevocacionesLecturaTce_TceAjeno</c>.
    /// </summary>
    public static RevocacionLecturaTenantTce Revocar(Guid tenantTceId, Guid revocadaPorUsuarioId, DateTime ahoraUtc)
    {
        if (tenantTceId == Guid.Empty)
            throw new ArgumentException("La revocación debe nombrar al Tenant TCE.", nameof(tenantTceId));
        if (revocadaPorUsuarioId == Guid.Empty)
            throw new ArgumentException("La revocación debe tener un autor.", nameof(revocadaPorUsuarioId));

        if (ahoraUtc.Kind != DateTimeKind.Utc)
            throw new ArgumentException("El instante debe estar en UTC.", nameof(ahoraUtc));

        return new RevocacionLecturaTenantTce
        {
            TenantTceId = tenantTceId,
            RevocadaPorUsuarioId = revocadaPorUsuarioId,
            RevocadaEnUtc = ahoraUtc,
        };
    }

    /// <summary>Devuelve la lectura a ese Tenant TCE. Una sola vez: revocar de nuevo es otra fila.</summary>
    public void Restablecer(Guid restablecidaPorUsuarioId, DateTime ahoraUtc)
    {
        if (restablecidaPorUsuarioId == Guid.Empty)
            throw new ArgumentException("El restablecimiento debe tener un autor.", nameof(restablecidaPorUsuarioId));
        if (!EstaVigente)
            throw new InvalidOperationException("La revocación de lectura ya estaba restablecida.");
        if (ahoraUtc.Kind != DateTimeKind.Utc)
            throw new ArgumentException("El instante debe estar en UTC.", nameof(ahoraUtc));
        if (ahoraUtc < RevocadaEnUtc)
            throw new ArgumentException("El restablecimiento no puede ser anterior a la revocación.", nameof(ahoraUtc));

        RestablecidaPorUsuarioId = restablecidaPorUsuarioId;
        RestablecidaEnUtc = ahoraUtc;
    }
}
