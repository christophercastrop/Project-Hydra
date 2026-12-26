using CaeManager.Domain.Trabajadores;

namespace CaeManager.Application.Inbound.FormulariosCentro;

/// <summary>
/// De quién se puede generar un formulario del Centro: Trabajadores de la Empresa propia, de alta en ella ese día. Lo usan el
/// plan, para no ofrecer una descarga que se va a rechazar, y la generación, que es quien lo decide.
/// </summary>
internal static class TrabajadoresDeFormularioCentro
{
    public static IQueryable<Trabajador> ConFormularioDelCentro(this IQueryable<Trabajador> trabajadores, Guid empresaPropiaId, DateOnly hoy) =>
        trabajadores.Where(t => t.EmpresaId == empresaPropiaId && !t.EstaEliminado && t.AnonimizadoEnUtc == null
            && (t.FechaAltaEmpresa == null || t.FechaAltaEmpresa <= hoy) && (t.FechaBajaEmpresa == null || t.FechaBajaEmpresa >= hoy));
}
