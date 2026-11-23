using CaeManager.Application.Inbound.AccesoFisico.IngresosTec;
using MediatR;

namespace CaeManager.Web.Features.Inbound.TenantTec.Servicios;

/// <summary>
/// Los ingresos de los Trabajadores del Tenant TEC en los Centros de los Tenants TCE con los que tiene contrato de acceso
/// (tarjeta 44, AF-15): entradas y salidas entre dos días peninsulares, ambos incluidos. La pantalla no filtra ni empareja nada:
/// lo que llega ya viene acotado por la consulta y por la función de la base.
/// </summary>
public interface IIngresosTenantTec
{
    Task<IReadOnlyList<IngresoTecDto>> ListarAsync(DateOnly desde, DateOnly hasta, CancellationToken ct = default);
}

/// <summary>Con datos reales: lo que devuelve <see cref="ObtenerIngresosTecQuery"/>. Los errores suben a la pantalla.</summary>
public sealed class IngresosTenantTecConBackend(IMediator mediator) : IIngresosTenantTec
{
    public Task<IReadOnlyList<IngresoTecDto>> ListarAsync(DateOnly desde, DateOnly hasta, CancellationToken ct = default) =>
        mediator.Send(new ObtenerIngresosTecQuery(desde, hasta), ct);
}
