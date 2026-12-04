using CaeManager.Domain.Visitas;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Visitas;

public interface IVisitasQueryContext
{
    IQueryable<Visita> Visitas { get; }
    IQueryable<VisitaTrabajador> VisitasTrabajadores { get; }

    /// <summary>
    /// ¿La Visita existe y es de ese Centro? Lo pregunta un handler que recibe la pareja VisitaId/CentroId y ya ha
    /// comprobado el alcance sobre el Centro: sin esto, un VisitaId de otro Centro colaría sus Trabajadores bajo un
    /// Centro visible. Vive en el contexto, y no en el handler, para que un consumidor del Núcleo
    /// (<c>ObtenerTrabajadoresVisitaSinAsignacionQueryHandler</c>) no tenga que referenciar la entidad
    /// <see cref="Visita"/> de Outbound (<c>Modulos-Nucleo-a-Outbound</c>, deuda que solo baja).
    /// </summary>
    Task<bool> VisitaEsDelCentroAsync(Guid visitaId, Guid centroId, CancellationToken cancellationToken = default) =>
        Visitas.AnyAsync(v => v.Id == visitaId && v.CentroId == centroId, cancellationToken);
}
