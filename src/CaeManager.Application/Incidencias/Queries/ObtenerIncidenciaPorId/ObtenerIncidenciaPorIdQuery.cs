using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Incidencias;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Incidencias;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Incidencias.Queries.ObtenerIncidenciaPorId;

[AreaDelEncargo("Incidencias")]
public record ObtenerIncidenciaPorIdQuery(Guid Id) : IRequest<IncidenciaDetalleDto?>;

public record IncidenciaDetalleDto(
    Guid Id, Guid CentroId, string CentroNombre, Guid? TrabajadorId, TipoIncidencia Tipo,
    GravedadIncidencia Gravedad, DateOnly FechaOcurrencia, string Descripcion, bool Resuelta, Guid Version,
    bool CentroEliminado = false);

public class ObtenerIncidenciaPorIdQueryHandler(ICentrosQueryContext centrosContext, IIncidenciasQueryContext incidenciasContext, IAlcanceDatosService alcanceDatos,
    ITenantActual tenantActual)
    : IRequestHandler<ObtenerIncidenciaPorIdQuery, IncidenciaDetalleDto?>
{
    public async Task<IncidenciaDetalleDto?> Handle(ObtenerIncidenciaPorIdQuery request, CancellationToken cancellationToken)
    {
        var conCentrosEliminados = await alcanceDatos.VeIncidenciasDeCentrosEliminadosAsync(cancellationToken);
        var (incidencias, centros) = AlcanceDeIncidencias.Tablas(
            incidenciasContext, centrosContext, tenantActual.TenantId, conCentrosEliminados);

        var incidencia = await (
            from i in incidencias
            join centro in centros on i.CentroId equals centro.Id
            where i.Id == request.Id
            select new IncidenciaDetalleDto(
                i.Id, i.CentroId, centro.Nombre, i.TrabajadorId, i.Tipo, i.Gravedad, i.FechaOcurrencia, i.Descripcion,
                i.Resuelta, i.Version, centro.EstaEliminado))
            .FirstOrDefaultAsync(cancellationToken);

        if (incidencia is null) return null;
        if (!conCentrosEliminados && !await alcanceDatos.CentroVisibleAsync(incidencia.CentroId, cancellationToken)) return null;

        return incidencia;
    }
}
