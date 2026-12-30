using CaeManager.Application.EstadoMaterializado;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Documentos;
using MediatR;

namespace CaeManager.Application.Dashboard.Queries;

/// <summary>
/// Los requisitos visibles de Trabajador y Empresa, incluidos los heredados y los de eventos.
/// Sin cobertura completa del Tenant propietario o con filas no fiables se calcula en el ámbito efectivo.
/// </summary>
[AreaDelEncargo("Dashboard")]
public record ObtenerCumplimientoExigidoTenantQuery(IReadOnlySet<Guid> CentroIds) : IRequest<MedicionExigible?>;

public class ObtenerCumplimientoExigidoTenantQueryHandler(ILectorCumplimientoDeDireccion lector)
    : IRequestHandler<ObtenerCumplimientoExigidoTenantQuery, MedicionExigible?>
{
    public Task<MedicionExigible?> Handle(ObtenerCumplimientoExigidoTenantQuery request, CancellationToken cancellationToken) =>
        lector.CumplimientoExigidoAsync(request.CentroIds, cancellationToken);
}

public static class CumplimientoExigidoDelAmbito
{
    /// <summary>Visión de cartera y la tasa ejecutiva suman las fracciones antes de redondear.</summary>
    public static FraccionCumplimiento DeCartera(IEnumerable<KpisDashboardDto> mediciones) =>
        FraccionCumplimiento.Sumar(mediciones.Where(k => !k.SinCarteraAsignada).Select(k => k.Fraccion));

    /// <summary>Incluye los requisitos heredados, los de evento y los pendientes bloqueantes de ambos colectivos.</summary>
    public static FraccionCumplimiento De(IEnumerable<ParDocumentalExigido> pares, IReadOnlySet<Guid> centroIds,
        IEnumerable<ParDocumentalDeEmpresaExigido>? empresas = null) =>
        FraccionCumplimiento.Sumar(CumplimientoDocumental.PorCentro(
            pares.Where(p => centroIds.Contains(p.CentroId)),
            (empresas ?? []).Where(p => centroIds.Contains(p.CentroId))).Values);
}
