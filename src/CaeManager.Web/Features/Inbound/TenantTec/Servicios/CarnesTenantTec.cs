using CaeManager.Application.Inbound.CredencialesAcceso.Queries.ObtenerCarnesTec;
using MediatR;

namespace CaeManager.Web.Features.Inbound.TenantTec.Servicios;

/// <summary>
/// Los carnés de los Trabajadores del Tenant TEC (tarjeta 40, AF-04), uno por Trabajador y Cliente empresarial.
/// La pantalla lista sin firmar y vuelve a pedir los QR firmados al descargar el PDF.
/// </summary>
public interface ICarnesTenantTec
{
    Task<IReadOnlyList<CarneTecDto>> ListarAsync(bool firmarQr = true, CancellationToken ct = default);
}

/// <summary>Con datos reales: lo que devuelve <see cref="ObtenerCarnesTecQuery"/>. Los errores suben a la pantalla.</summary>
public sealed class CarnesTenantTecConBackend(IMediator mediator) : ICarnesTenantTec
{
    public Task<IReadOnlyList<CarneTecDto>> ListarAsync(bool firmarQr = true, CancellationToken ct = default) =>
        mediator.Send(new ObtenerCarnesTecQuery(firmarQr, AvisarSinPermiso: true), ct);
}
