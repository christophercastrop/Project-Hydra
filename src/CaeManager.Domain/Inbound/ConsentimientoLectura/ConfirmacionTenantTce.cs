using CaeManager.Domain.Common;

namespace CaeManager.Domain.Inbound.ConsentimientoLectura;

public enum EstadoConfirmacionTenantTce { Confirmado, Rechazado }

/// <summary>
/// El Tenant TEC confirma o rechaza a un Tenant TCE (CA-22, D-5; B-09a). Vive en el Tenant TEC (P-1): el Tenant TCE no la ve
/// ni la fabrica (RLS). Sin una vigente en estado Confirmado, <c>app_inbound_lectura_del_contrato</c> no da lectura de
/// ese Tenant TEC aunque haya un contrato Activo vinculado y consentimiento sin revocar; la vía M1
/// (<c>AutorizacionesLecturaDocumental</c>) sigue aparte hasta su retirada (B9-4). <see cref="TenantTceId"/> es de otro
/// Tenant: sin FK posible.
/// <para>
/// Solo añade (patrón de <see cref="RevocacionLecturaTenantTce"/>): la decisión de una fila no cambia; <see cref="CambiarDecision"/>
/// la cierra una vez y abre otra fila con la contraria. Un índice único filtrado (una vigente por par) y un disparador lo repiten.
/// </para>
/// </summary>
public class ConfirmacionTenantTce : EntidadConTenant
{
    public Guid TenantTceId { get; private set; }
    public EstadoConfirmacionTenantTce Estado { get; private set; }

    /// <summary>Quien decidió: el actor real, Guid suelto hacia <c>ApplicationUser</c>.</summary>
    public Guid DecididaPorUsuarioId { get; private set; }
    public DateTime DecididaEnUtc { get; private set; }

    /// <summary>Se escriben una sola vez, juntos, al cambiar de decisión.</summary>
    public Guid? SustituidaPorUsuarioId { get; private set; }
    public DateTime? SustituidaEnUtc { get; private set; }

    public bool EstaVigente => SustituidaEnUtc is null;
    public bool DaLectura => EstaVigente && Estado == EstadoConfirmacionTenantTce.Confirmado;

    private ConfirmacionTenantTce()
    {
        // Requerido por EF Core.
    }

    /// <summary>Que no sea el propio Tenant lo repite el CHECK <c>CK_ConfirmacionesTenantTce_TceAjeno</c>: el TenantId se sella al guardar.</summary>
    public static ConfirmacionTenantTce Confirmar(Guid tenantTceId, Guid decididaPorUsuarioId, DateTime ahoraUtc) =>
        Decidir(tenantTceId, EstadoConfirmacionTenantTce.Confirmado, decididaPorUsuarioId, ahoraUtc);

    public static ConfirmacionTenantTce Rechazar(Guid tenantTceId, Guid decididaPorUsuarioId, DateTime ahoraUtc) =>
        Decidir(tenantTceId, EstadoConfirmacionTenantTce.Rechazado, decididaPorUsuarioId, ahoraUtc);

    /// <summary>Cierra esta decisión y devuelve la contraria en una fila nueva. Si un Rechazado se revierte, y quién, lo decide B-09b.</summary>
    public ConfirmacionTenantTce CambiarDecision(Guid decididaPorUsuarioId, DateTime ahoraUtc)
    {
        if (decididaPorUsuarioId == Guid.Empty)
            throw new ArgumentException("El cambio de decisión debe tener un autor.", nameof(decididaPorUsuarioId));
        if (!EstaVigente)
            throw new InvalidOperationException("La decisión sobre el Tenant TCE ya estaba sustituida.");

        var contraria = Estado == EstadoConfirmacionTenantTce.Confirmado
            ? EstadoConfirmacionTenantTce.Rechazado
            : EstadoConfirmacionTenantTce.Confirmado;
        var nueva = Decidir(TenantTceId, contraria, decididaPorUsuarioId, ahoraUtc);
        if (ahoraUtc < DecididaEnUtc)
            throw new ArgumentException("El cambio de decisión no puede ser anterior a la decisión.", nameof(ahoraUtc));

        SustituidaPorUsuarioId = decididaPorUsuarioId;
        SustituidaEnUtc = ahoraUtc;
        return nueva;
    }

    private static ConfirmacionTenantTce Decidir(Guid tenantTceId, EstadoConfirmacionTenantTce estado, Guid decididaPorUsuarioId, DateTime ahoraUtc)
    {
        if (tenantTceId == Guid.Empty)
            throw new ArgumentException("La decisión debe nombrar al Tenant TCE.", nameof(tenantTceId));
        if (decididaPorUsuarioId == Guid.Empty)
            throw new ArgumentException("La decisión debe tener un autor.", nameof(decididaPorUsuarioId));

        if (ahoraUtc.Kind != DateTimeKind.Utc)
            throw new ArgumentException("El instante debe estar en UTC.", nameof(ahoraUtc));

        return new ConfirmacionTenantTce
        {
            TenantTceId = tenantTceId,
            Estado = estado,
            DecididaPorUsuarioId = decididaPorUsuarioId,
            DecididaEnUtc = ahoraUtc,
        };
    }
}
