using CaeManager.Application.Inbound.CredencialesAcceso.Queries.ObtenerCarnesTec;
using MediatR;

namespace CaeManager.Web.Features.Inbound.TenantTec.Servicios;

/// <summary>
/// Los carnés de los Trabajadores del Tenant TEC (tarjeta 40, AF-04): uno por Trabajador y Cliente. La pantalla los lista y
/// genera el PDF del que se descarga; los QR firmados nunca se pintan en la página.
/// </summary>
public interface ICarnesTenantTec
{
    Task<IReadOnlyList<CarneTecDto>> ListarAsync(CancellationToken ct = default);
}

/// <summary>Con datos reales: lo que devuelve <see cref="ObtenerCarnesTecQuery"/>. Los errores suben a la pantalla.</summary>
public sealed class CarnesTenantTecConBackend(IMediator mediator) : ICarnesTenantTec
{
    public Task<IReadOnlyList<CarneTecDto>> ListarAsync(CancellationToken ct = default) =>
        mediator.Send(new ObtenerCarnesTecQuery(), ct);
}
