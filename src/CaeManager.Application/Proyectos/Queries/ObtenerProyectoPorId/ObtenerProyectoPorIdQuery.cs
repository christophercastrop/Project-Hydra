using CaeManager.Application.Auditoria;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Proyectos;
using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Documentos;
using CaeManager.Application.Empresas;
using CaeManager.Application.Proyectos;
using CaeManager.Application.Trabajadores;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Proyectos.Queries.ObtenerProyectoPorId;

[AreaDelEncargo("Proyectos")]
public record ObtenerProyectoPorIdQuery(Guid Id) : IRequest<ProyectoDetalleDto?>;

public record ProyectoDetalleDto(
    Guid Id,
    Guid ClienteId,
    string ClienteRazonSocial,
    Guid CentroId,
    string CentroNombre,
    string Nombre,
    DateOnly FechaInicio,
    DateOnly? FechaFinPrevista,
    DateOnly? FechaCierreReal,
    bool EstaAbierto,
    string? Notas,
    int TecnicosActivos,
    int DocumentosGestionados,
    Guid Version,
    // La «Nota interna» la decide la política única; la página obedece esta bandera para pintar la caja.
    bool NotaInternaVisible = false,
    TipoProyecto Tipo = TipoProyecto.Obra);

public class ObtenerProyectoPorIdQueryHandler(
    ICentrosQueryContext centrosContext, IEmpresasQueryContext empresasContext, IDocumentosQueryContext documentosContext,
    IProyectosQueryContext proyectosContext, ITrabajadoresQueryContext trabajadoresContext, IAlcanceDatosService alcanceDatos,
    IPoliticaNotaInterna politicaNotaInterna)
    : IRequestHandler<ObtenerProyectoPorIdQuery, ProyectoDetalleDto?>, IVisibilidadFichaDeAuditoria
{
    string IVisibilidadFichaDeAuditoria.EntidadTipo => "Proyecto";

    async Task<bool> IVisibilidadFichaDeAuditoria.EsVisibleAsync(Guid entidadId, CancellationToken cancellationToken) =>
        await ObtenerProyectoVisibleAsync(entidadId, cancellationToken) is not null;

    public async Task<ProyectoDetalleDto?> Handle(ObtenerProyectoPorIdQuery request, CancellationToken cancellationToken)
    {
        var proyecto = await ObtenerProyectoVisibleAsync(request.Id, cancellationToken);
        if (proyecto is null) return null;

        var clienteRazonSocial = await empresasContext.Empresas
            .Where(c => c.Id == proyecto.ClienteId).Select(c => c.RazonSocial).FirstAsync(cancellationToken);
        var centroNombre = await centrosContext.Centros
            .Where(c => c.Id == proyecto.CentroId).Select(c => c.Nombre).FirstAsync(cancellationToken);

        var trabajadorIdsVisibles = await alcanceDatos.ObtenerTrabajadorIdsVisiblesAsync(cancellationToken);
        var trabajadores = trabajadoresContext.Trabajadores;
        if (trabajadorIdsVisibles is not null)
            trabajadores = trabajadores.Where(t => trabajadorIdsVisibles.Contains(t.Id));

        var tecnicosActivos = await (
            from tecnico in proyectosContext.ProyectosTecnicos
            where tecnico.ProyectoId == proyecto.Id && tecnico.FechaBaja == null
            join trabajador in trabajadores on tecnico.TrabajadorId equals trabajador.Id
            select tecnico).CountAsync(cancellationToken);
        var documentosGestionados = await documentosContext.Documentos
            .CountAsync(d => d.ProyectoId == proyecto.Id, cancellationToken);

        var conNotaInterna = await politicaNotaInterna.PuedeLeerAsync(cancellationToken);

        return new ProyectoDetalleDto(
            proyecto.Id, proyecto.ClienteId, clienteRazonSocial, proyecto.CentroId, centroNombre, proyecto.Nombre,
            proyecto.FechaInicio, proyecto.FechaFinPrevista, proyecto.FechaCierreReal, proyecto.FechaCierreReal == null,
            conNotaInterna ? proyecto.Notas : null, tecnicosActivos, documentosGestionados, proyecto.Version, conNotaInterna,
            proyecto.Tipo);
    }

    private async Task<Proyecto?> ObtenerProyectoVisibleAsync(Guid proyectoId, CancellationToken cancellationToken)
    {
        var proyecto = await proyectosContext.Proyectos.FirstOrDefaultAsync(p => p.Id == proyectoId, cancellationToken);
        if (proyecto is null) return null;

        var clienteIdsVisibles = await alcanceDatos.ObtenerClienteIdsVisiblesAsync(cancellationToken);
        return clienteIdsVisibles is null || clienteIdsVisibles.Contains(proyecto.ClienteId) ? proyecto : null;
    }
}
