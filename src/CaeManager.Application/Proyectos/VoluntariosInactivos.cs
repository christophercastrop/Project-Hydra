using CaeManager.Application.Trabajadores;
using CaeManager.Domain.Common;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Proyectos;

/// <summary>Responde <see cref="IVoluntariosInactivos"/> con la regla única de <see cref="ActividadVoluntarios"/>.</summary>
public class VoluntariosInactivos(ITrabajadoresQueryContext trabajadoresContext, IProyectosQueryContext proyectosContext)
    : IVoluntariosInactivos
{
    public async Task<IReadOnlySet<Guid>> EntreAsync(IReadOnlyCollection<Guid> trabajadorIds, CancellationToken cancellationToken)
    {
        if (trabajadorIds.Count == 0)
            return new HashSet<Guid>();

        return (await ActividadVoluntarios
                .VoluntariosInactivosIds(trabajadoresContext.Trabajadores, proyectosContext, DiaDeNegocio.Hoy())
                .Where(id => trabajadorIds.Contains(id))
                .ToListAsync(cancellationToken))
            .ToHashSet();
    }
}
