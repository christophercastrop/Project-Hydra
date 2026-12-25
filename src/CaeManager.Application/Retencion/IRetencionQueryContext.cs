using CaeManager.Domain.Retencion;

namespace CaeManager.Application.Retencion;

public interface IRetencionQueryContext
{
    IQueryable<SolicitudPurga> SolicitudesPurga { get; }
    IQueryable<DocumentoPropuestoPurga> DocumentosPropuestosPurga { get; }

    /// <summary>Hasta cuándo llega cada Visita no cancelada de cada Trabajador, sin contar las que están en la papelera.</summary>
    IQueryable<FinDeVisitaDeTrabajador> FinesDeVisita { get; }
}
