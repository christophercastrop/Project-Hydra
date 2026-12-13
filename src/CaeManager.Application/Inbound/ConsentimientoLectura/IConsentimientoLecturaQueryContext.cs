using CaeManager.Domain.Inbound.AutorizacionesLectura;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ConsentimientoLectura;

public sealed record EmpresaAutorizanteTec(string RazonSocial, string? Cif)
{
    internal static async Task<EmpresaAutorizanteTec?> ResolverAsync(
        IConsentimientoLecturaQueryContext contexto, CancellationToken cancellationToken)
    {
        // EP-6: comprobar la unicidad antes de descartar identificaciones incompletas.
        var propias = await contexto.EmpresasAutorizantes.Take(2).ToListAsync(cancellationToken);
        return propias is [var propia] && !string.IsNullOrWhiteSpace(propia.RazonSocial) && !string.IsNullOrWhiteSpace(propia.Cif)
            ? propia
            : null;
    }
}

/// <summary>
/// Lectura de las tablas del Tenant TEC que dicen quién lee sus Documentos (B-09b). Todas viven en el Tenant TEC, su
/// Tenant propietario: el filtro de Tenant y RLS solo dejan ver las del Tenant activo, y el Tenant TCE nunca las ve por aquí.
/// Las asignaciones de un contrato suyo solo las lee por la función DEFINER <c>app_inbound_tce_asignaciones_del_contrato_v2</c>
/// (<c>ILectorAsignacionesContratoTce</c>).
/// </summary>
public interface IConsentimientoLecturaQueryContext
{
    /// <summary>Solo la identificación de las Empresas propias no eliminadas del Tenant TEC activo.</summary>
    IQueryable<EmpresaAutorizanteTec> EmpresasAutorizantes { get; }

    IQueryable<ConsentimientoLecturaDocumental> ConsentimientosLecturaDocumental { get; }

    IQueryable<RevocacionLecturaTenantTce> RevocacionesLecturaTenantTce { get; }

    IQueryable<ConfirmacionTenantTce> ConfirmacionesTenantTce { get; }

    IQueryable<AsignacionTrabajadorContratoAcceso> AsignacionesTrabajadorContratoAcceso { get; }

    /// <summary>La traza de lecturas que la base deja en el Tenant TEC (solo la escribe la base).</summary>
    IQueryable<AccesoLecturaInbound> AccesosLecturaInbound { get; }
}
