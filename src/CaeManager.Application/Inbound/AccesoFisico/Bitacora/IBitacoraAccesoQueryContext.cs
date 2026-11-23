using CaeManager.Domain.Inbound.AccesoFisico;

namespace CaeManager.Application.Inbound.AccesoFisico.Bitacora;

/// <summary>Lectura de la bitácora de control de acceso físico (AF-08). Solo lectura: las filas las escribe AF-06b.</summary>
public interface IBitacoraAccesoQueryContext
{
    IQueryable<RegistroAcceso> RegistrosAcceso { get; }
}
