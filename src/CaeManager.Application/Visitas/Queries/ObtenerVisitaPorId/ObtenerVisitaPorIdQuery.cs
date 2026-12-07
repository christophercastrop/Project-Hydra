using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.Visitas;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Visitas.Queries.ObtenerVisitaPorId;

/// <summary>Datos para editar la Visita, con los Ids de los Trabajadores vinculados que se pueden ver.</summary>
[AreaDelEncargo("Visitas")]
public record ObtenerVisitaPorIdQuery(Guid Id) : IRequest<VisitaDetalleDto?>;

public record VisitaDetalleDto(
    Guid Id,
    Guid CentroId,
    string CentroNombre,
    string ClienteRazonSocial,
    string EmpresaRazonSocial,
    DateOnly FechaInicio,
    DateOnly FechaFin,
    IReadOnlyList<Guid> TrabajadorIds,
    bool NotificadoCliente,
    string? Notas,
    TimeOnly? HoraEstimadaAcceso,
    Guid Version,
    bool NotaInternaVisible = false);

public class ObtenerVisitaPorIdQueryHandler(
    ICentrosQueryContext centrosContext, IEmpresasQueryContext empresasContext, IVisitasQueryContext visitasContext, IAlcanceDatosService alcanceDatos,
    IPoliticaNotaInterna politicaNotaInterna)
    : IRequestHandler<ObtenerVisitaPorIdQuery, VisitaDetalleDto?>
{
    public async Task<VisitaDetalleDto?> Handle(ObtenerVisitaPorIdQuery request, CancellationToken cancellationToken)
    {
        var visita = await (
            from v in visitasContext.Visitas
            join centro in centrosContext.Centros on v.CentroId equals centro.Id
            // F3b — ClienteId ahora repunta contra Empresas (join independiente
            // del de EmpresaId de abajo: son dos roles distintos sobre la misma tabla).
            join cliente in empresasContext.Empresas on centro.ClienteId equals cliente.Id
            join empresa in empresasContext.Empresas on centro.EmpresaId equals empresa.Id
            where v.Id == request.Id
            select new
            {
                v.Id,
                v.CentroId,
                CentroNombre = centro.Nombre,
                ClienteRazonSocial = cliente.RazonSocial,
                EmpresaRazonSocial = empresa.RazonSocial,
                v.FechaInicio,
                v.FechaFin,
                v.NotificadoCliente,
                v.Notas,
                v.HoraEstimadaAcceso,
                v.Version
            })
            .FirstOrDefaultAsync(cancellationToken);

        if (visita is null) return null;
        if (!await alcanceDatos.CentroVisibleAsync(visita.CentroId, cancellationToken)) return null;

        var trabajadoresVisibles = await alcanceDatos.ObtenerTrabajadorIdsVisiblesAsync(cancellationToken);
        var vinculosVisibles = visitasContext.VisitasTrabajadores
            .Where(vt => vt.VisitaId == request.Id);
        if (trabajadoresVisibles is not null)
            vinculosVisibles = vinculosVisibles.Where(vt => trabajadoresVisibles.Contains(vt.TrabajadorId));

        var trabajadorIds = await vinculosVisibles
            .Select(vt => vt.TrabajadorId)
            .ToListAsync(cancellationToken);

        var conNotaInterna = await politicaNotaInterna.PuedeLeerAsync(cancellationToken);

        return new VisitaDetalleDto(
            visita.Id, visita.CentroId, visita.CentroNombre, visita.ClienteRazonSocial, visita.EmpresaRazonSocial,
            visita.FechaInicio, visita.FechaFin, trabajadorIds, visita.NotificadoCliente, conNotaInterna ? visita.Notas : null,
            visita.HoraEstimadaAcceso, visita.Version, conNotaInterna);
    }
}
