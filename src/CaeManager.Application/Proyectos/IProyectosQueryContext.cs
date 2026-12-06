using CaeManager.Domain.Proyectos;

namespace CaeManager.Application.Proyectos;

public interface IProyectosQueryContext
{
    IQueryable<Proyecto> Proyectos { get; }
    IQueryable<ProyectoTecnico> ProyectosTecnicos { get; }
}

public interface IDetalleProyectoQueryContext : IProyectosQueryContext
{
    /// <summary>Asignaciones cuyo Trabajador está presente en la consulta de Trabajadores.</summary>
    IQueryable<ProyectoTecnico> ProyectosTecnicosConTrabajador { get; }
}

/// <summary>Requisitos documentales de los eventos y sus plantillas (ver <see cref="TipoProyecto.Evento"/>).</summary>
public interface IRequisitosEventoQueryContext
{
    IQueryable<ProyectoRequisito> ProyectosRequisitos { get; }
    IQueryable<PlantillaRequisitosEvento> PlantillasRequisitosEvento { get; }
    IQueryable<PlantillaRequisitosEventoTipo> PlantillasRequisitosEventoTipos { get; }
}
