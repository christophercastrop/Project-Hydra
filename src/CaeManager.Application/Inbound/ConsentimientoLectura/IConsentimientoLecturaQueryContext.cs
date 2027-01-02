using CaeManager.Domain.Inbound.AutorizacionesLectura;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ConsentimientoLectura;

public sealed record DocumentoDelRegistroTec
{
    public required Guid DocumentoId { get; init; }
    public string? Tipo { get; init; }
    public DateOnly? FechaEmision { get; init; }
    public string? TitularDocumento { get; init; }
}

public sealed record EmpresaAutorizanteTec(string RazonSocial, string? Cif, Guid EmpresaId = default)
{
    // Si aparecen otras Empresas propias tras mostrar la única, se debe volver a leer y elegir.
    public bool RequiereEleccion { get; init; }

    internal static async Task<(EmpresaAutorizanteTec? Unica, IReadOnlyList<EmpresaAutorizanteTec> Opciones)> ConsultarAsync(
        IConsentimientoLecturaQueryContext contexto, CancellationToken cancellationToken)
    {
        var propias = await contexto.EmpresasAutorizantes.ToListAsync(cancellationToken);
        if (propias.Any(e => e.EmpresaId == Guid.Empty) || propias.DistinctBy(e => e.EmpresaId).Count() != propias.Count)
            return (null, []);

        // Contar antes de descartar identificaciones incompletas. Nunca elegir por orden ni por CIF.
        var identificadas = propias.Where(e => !string.IsNullOrWhiteSpace(e.RazonSocial) && !string.IsNullOrWhiteSpace(e.Cif));
        return propias.Count == 1
            ? (identificadas.SingleOrDefault(), [])
            : (null, identificadas.OrderBy(e => e.RazonSocial).ThenBy(e => e.EmpresaId)
                .Select(e => e with { RequiereEleccion = true }).ToArray());
    }

    internal static async Task<bool> SigueDisponibleAsync(
        IConsentimientoLecturaQueryContext contexto, EmpresaAutorizanteTec mostrada, CancellationToken cancellationToken)
    {
        var (unica, opciones) = await ConsultarAsync(contexto, cancellationToken);
        return mostrada is not null && (mostrada == unica || opciones.Contains(mostrada));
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

    /// <summary>Quien continuó sin autorizar en su primer acceso. Solo evita volver a ofrecerlo: nunca cuenta como permiso.</summary>
    IQueryable<ContinuacionSinAutorizacion> ContinuacionesSinAutorizacion { get; }

    IQueryable<RevocacionLecturaTenantTce> RevocacionesLecturaTenantTce { get; }

    IQueryable<ConfirmacionTenantTce> ConfirmacionesTenantTce { get; }

    IQueryable<AsignacionTrabajadorContratoAcceso> AsignacionesTrabajadorContratoAcceso { get; }

    /// <summary>Solo los datos del Documento necesarios para distinguir las aperturas del Tenant propietario.</summary>
    IQueryable<DocumentoDelRegistroTec> DocumentosDelRegistro { get; }

    /// <summary>La traza de lecturas que la base deja en el Tenant TEC (solo la escribe la base).</summary>
    IQueryable<AccesoLecturaInbound> AccesosLecturaInbound { get; }
}

internal static class RelacionesLecturaTec
{
    internal static IQueryable<AsignacionTrabajadorContratoAcceso> SinCierreEfectivo(
        this IQueryable<AsignacionTrabajadorContratoAcceso> filas)
    {
        var hoy = CaeManager.Domain.Common.DiaDeNegocio.Hoy();
        return filas.Where(a => a.FinPorCierre == null || hoy <= a.FinPorCierre);
    }

    // Mismo criterio que IConsentimientoLecturaRepository.TieneRelacionPropiaConTenantTceAsync para revocar.
    // Incluso una confirmación sustituida o una asignación retirada identifica al Tenant TCE, sin darle lectura.
    internal static IQueryable<Guid> TenantsTceConRelacionPropia(this IConsentimientoLecturaQueryContext contexto) =>
        contexto.ConfirmacionesTenantTce.Select(c => c.TenantTceId)
            .Union(contexto.AsignacionesTrabajadorContratoAcceso.Select(a => a.TenantTceId));
}
