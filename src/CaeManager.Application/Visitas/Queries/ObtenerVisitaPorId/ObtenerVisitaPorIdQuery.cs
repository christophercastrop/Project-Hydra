using CaeManager.Application.Auditoria;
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
    : IRequestHandler<ObtenerVisitaPorIdQuery, VisitaDetalleDto?>, IVisibilidadFichaDeAuditoria
{
    string IVisibilidadFichaDeAuditoria.EntidadTipo => "Visita";

    async Task<bool> IVisibilidadFichaDeAuditoria.EsVisibleAsync(Guid entidadId, CancellationToken cancellationToken)
    {
        var fichas = await ConsultarFichaVisibleAsync(entidadId, cancellationToken);
        return await fichas.AnyAsync(cancellationToken);
    }

    public async Task<VisitaDetalleDto?> Handle(ObtenerVisitaPorIdQuery request, CancellationToken cancellationToken)
    {
        var fichas = await ConsultarFichaVisibleAsync(request.Id, cancellationToken);
        var visita = await fichas.FirstOrDefaultAsync(cancellationToken);
        if (visita is null) return null;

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
            visita.Id, visita.CentroId, visita.CentroNombre, visita.ClienteEmpresarialRazonSocial, visita.EmpresaPropiaRazonSocial,
            visita.FechaInicio, visita.FechaFin, trabajadorIds, visita.NotificadoCliente, conNotaInterna ? visita.Notas : null,
            visita.HoraEstimadaAcceso, visita.Version, conNotaInterna);
    }

    private async Task<IQueryable<FilaFicha>> ConsultarFichaVisibleAsync(Guid id, CancellationToken cancellationToken)
    {
        var centrosVisibles = await alcanceDatos.CentrosVisiblesAsync(cancellationToken);
        var visitas = visitasContext.Visitas.Where(v => v.Id == id);
        if (centrosVisibles is not null)
            visitas = visitas.Where(v => centrosVisibles.Contains(v.CentroId));

        // Los filtros de EF se aplican a la Visita, al Centro y a las dos Empresas del Centro.
        return from visita in visitas
               join centro in centrosContext.Centros on visita.CentroId equals centro.Id
               join clienteEmpresarial in empresasContext.Empresas on centro.ClienteId equals clienteEmpresarial.Id
               join empresaPropia in empresasContext.Empresas on centro.EmpresaId equals empresaPropia.Id
               select new FilaFicha(
                   visita.Id, visita.CentroId, centro.Nombre, clienteEmpresarial.RazonSocial, empresaPropia.RazonSocial,
                   visita.FechaInicio, visita.FechaFin, visita.NotificadoCliente, visita.Notas,
                   visita.HoraEstimadaAcceso, visita.Version);
    }

    private sealed record FilaFicha(
        Guid Id,
        Guid CentroId,
        string CentroNombre,
        string ClienteEmpresarialRazonSocial,
        string EmpresaPropiaRazonSocial,
        DateOnly FechaInicio,
        DateOnly FechaFin,
        bool NotificadoCliente,
        string? Notas,
        TimeOnly? HoraEstimadaAcceso,
        Guid Version);
}
