using CaeManager.Application.Common;
using CaeManager.Application.Proyectos;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.Trabajadores;
using CaeManager.Domain.Proyectos;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Proyectos.Queries.ObtenerTecnicosProyecto;

[AreaDelEncargo("Proyectos")]
public record ObtenerTecnicosProyectoQuery(Guid ProyectoId) : IRequest<IReadOnlyList<TecnicoProyectoDto>>;

/// <param name="MotivoBaja">
/// Por qué se dio de baja (D-4, #2005): una baja del Sistema al cerrar el evento se distingue de una desasignación
/// hecha a mano. Nulo si está activo o si la baja es anterior a la columna.
/// </param>
public record TecnicoProyectoDto(
    Guid Id, Guid TrabajadorId, string TrabajadorNombreCompleto,
    DateOnly FechaAlta, DateOnly? FechaBaja, bool EstaActivo,
    MotivoBajaProyectoTecnico? MotivoBaja = null);

/// <summary>
/// Comprueba la visibilidad del Proyecto por su Cliente empresarial (<see cref="ProyectoAutorizacion"/>).
/// Tanto las altas vigentes como las bajas se muestran solo para Trabajadores dentro del ámbito
/// efectivo del usuario, incluida una Asignación de Operación acotada a un Cliente empresarial (D-7).
/// </summary>
public class ObtenerTecnicosProyectoQueryHandler(IProyectosQueryContext proyectosContext, ITrabajadoresQueryContext trabajadoresContext, IAlcanceDatosService alcanceDatos)
    : IRequestHandler<ObtenerTecnicosProyectoQuery, IReadOnlyList<TecnicoProyectoDto>>
{
    public async Task<IReadOnlyList<TecnicoProyectoDto>> Handle(ObtenerTecnicosProyectoQuery request, CancellationToken cancellationToken)
    {
        var empresaClienteDelProyecto = await proyectosContext.Proyectos
            .Where(p => p.Id == request.ProyectoId)
            .Select(p => p.ClienteId)
            .ToListAsync(cancellationToken);

        // Un Proyecto inexistente o fuera del ámbito efectivo devuelve una lista vacía.
        if (empresaClienteDelProyecto.Count == 0
            || !await ProyectoAutorizacion.VisibleAsync(empresaClienteDelProyecto[0], alcanceDatos, cancellationToken))
            return [];

        var trabajadorIdsVisibles = await alcanceDatos.ObtenerTrabajadorIdsVisiblesAsync(cancellationToken);
        var trabajadores = trabajadoresContext.Trabajadores;
        if (trabajadorIdsVisibles is not null)
            trabajadores = trabajadores.Where(t => trabajadorIdsVisibles.Contains(t.Id));

        var consulta =
            from proyectoTecnico in proyectosContext.ProyectosTecnicos
            where proyectoTecnico.ProyectoId == request.ProyectoId
            join trabajador in trabajadores on proyectoTecnico.TrabajadorId equals trabajador.Id
            orderby proyectoTecnico.FechaAlta descending
            select new TecnicoProyectoDto(
                proyectoTecnico.Id, trabajador.Id, trabajador.Nombre + " " + trabajador.Apellidos,
                proyectoTecnico.FechaAlta, proyectoTecnico.FechaBaja, proyectoTecnico.FechaBaja == null,
                proyectoTecnico.MotivoBaja);

        return await consulta.ToListAsync(cancellationToken);
    }
}
