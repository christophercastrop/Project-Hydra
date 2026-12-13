using CaeManager.Domain.Common;

namespace CaeManager.Domain.Tenants;

/// <summary>
/// CIF o NIF del Tenant propietario, normalizado con <see cref="ValidadorIdentificacion.Normalizar"/>.
/// <para>
/// Vive en su propia tabla y no en <c>Tenants</c>: el NIF de una persona física es un dato personal
/// (DA-11) y <c>Tenants</c> la leen sin restricción por Tenant los tres roles de la aplicación. La tabla
/// tiene RLS con FORCE y una sola vía de escritura para los roles de la aplicación: el INSERT de
/// <c>cae_app_aprovisionamiento</c>, solo de la fila del Tenant del contexto firmado
/// (<c>aprovisionamiento_declara_cif_del_tenant</c>, decisión de Chris del 2026-12-05, opción 1). Lo usa
/// <c>MarcarTenantComoParticipanteTecCommand</c>, donde el Actor de Plataforma TALVEG declara el CIF. Ningún rol
/// de la aplicación la lee, la actualiza ni la borra: la leen funciones SECURITY DEFINER (el cotejo de CIF
/// Inbound y la comprobación de CIF ocupado del alta) y las identidades que evitan la RLS (con FORCE, el rol
/// propietario sin <c>BYPASSRLS</c> tampoco ve ninguna fila). El registro de auditoría de la declaración, que sí
/// leen <c>cae_app_soporte</c>, <c>cae_app_aprovisionamiento</c> y la exportación completa, lleva <see cref="Cif"/>
/// enmascarado (<c>AuditoriaInterceptor</c>, punto 16).
/// </para>
/// <para>
/// Una fila por Tenant (<see cref="TenantId"/> es la clave) y un CIF por Tenant entre todos los Tenants
/// (DM-5), con un índice único global. Un Tenant sin fila es un Tenant sin CIF declarado: los anteriores
/// al alta autónoma no se rellenan. Al declararlo se exige que coincida con el de la única Empresa propia viva
/// del Tenant propietario. Una edición posterior de la Empresa no modifica la declaración global.
/// </para>
/// <para>
/// No hereda de <c>EntidadConTenant</c>: no es un dato operativo del Tenant, sino un identificador de
/// plataforma que solo usa el alta, y no lleva filtro de Tenant ni política de aislamiento.
/// </para>
/// </summary>
public sealed class CifPropietarioTenant
{
    public const int LongitudMaxima = 20;

    public Guid TenantId { get; private set; }

    public string Cif { get; private set; } = null!;

    private CifPropietarioTenant()
    {
        // Requerido por EF Core.
    }

    /// <summary>
    /// Construye la declaración normalizada. Antes de guardarla, el comando y la siembra cotejan la Empresa propia
    /// dentro de la transacción. La base aplica la unicidad entre Tenants.
    /// Cambiar el CIF de un Tenant propietario ya declarado no tiene regla de producto todavía.
    /// </summary>
    public static CifPropietarioTenant Declarar(Guid tenantId, string cif)
    {
        if (tenantId == Guid.Empty)
            throw new ArgumentException("El Tenant propietario es obligatorio.", nameof(tenantId));

        var normalizado = Normalizado(cif)
            ?? throw new ArgumentException("El CIF o NIF del Tenant propietario no es válido.", nameof(cif));

        return new CifPropietarioTenant { TenantId = tenantId, Cif = normalizado };
    }

    /// <summary>
    /// Si <paramref name="cif"/> se puede declarar como CIF o NIF del Tenant propietario: el mismo criterio que
    /// <see cref="Declarar"/>, para que el validador del comando no lo repita.
    /// </summary>
    public static bool EsValido(string? cif) => Normalizado(cif) is not null;

    private static string? Normalizado(string? cif)
    {
        var normalizado = ValidadorIdentificacion.Normalizar(cif);
        return normalizado is null || normalizado.Length > LongitudMaxima || !ValidadorIdentificacion.EsIdentificacionFiscalValida(normalizado)
            ? null
            : normalizado;
    }
}
