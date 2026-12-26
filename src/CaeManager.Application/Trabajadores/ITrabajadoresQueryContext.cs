using CaeManager.Domain.Trabajadores;

namespace CaeManager.Application.Trabajadores;

public interface ITrabajadoresQueryContext
{
    IQueryable<Trabajador> Trabajadores { get; }

    /// <summary>
    /// Las detecciones de un Documento en uso: al renovarlo o eliminarlo, las suyas dejan de ofrecerse y de contarse, y la fila
    /// se conserva. El conjunto del mismo nombre del contexto de datos no filtra.
    /// </summary>
    IQueryable<DeteccionTrabajador> DeteccionesTrabajador { get; }
}
