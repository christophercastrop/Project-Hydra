using CaeManager.Application.Inbound.AccesoFisico.IngresosTec;
using MediatR;

namespace CaeManager.Web.Features.Inbound.TenantTec.Servicios;

/// <summary>
/// Los ingresos de los Trabajadores del Tenant TEC en los Centros de los Tenants TCE con los que tiene contrato de acceso
/// (tarjeta 44, AF-15). La consulta acota las entradas y salidas a dos fechas peninsulares, ambas incluidas.
/// La pantalla filtra los resultados por Centro de Trabajo y por el texto de búsqueda.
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
