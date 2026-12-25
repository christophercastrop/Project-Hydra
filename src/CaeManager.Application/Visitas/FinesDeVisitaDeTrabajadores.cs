using CaeManager.Application.Retencion;
using CaeManager.Domain.Visitas;

namespace CaeManager.Application.Visitas;

/// <summary>
/// Qué Visitas cuentan para el plazo de conservación de un Trabajador: las no canceladas en las que sigue incluido, ya
/// pasadas o futuras. Quitarlo de la Visita es una baja física, así que basta con que exista la fila.
/// <para>
/// Una Visita en la papelera no cuenta. Se comprueba aquí y no se deja al filtro global porque las consultas de purga lo
/// ignoran para alcanzar a los Trabajadores y Documentos de la papelera, e ignorarlo vale para la consulta entera. Por
/// lo mismo, quien llama acota por Tenant propietario.
/// </para>
/// </summary>
public static class FinesDeVisitaDeTrabajadores
{
    public static IQueryable<FinDeVisitaDeTrabajador> De(
        IQueryable<Visita> visitas, IQueryable<VisitaTrabajador> visitasTrabajadores) =>
        visitas
            .Where(v => !v.EstaCancelada && !v.EstaEliminado)
            .Join(visitasTrabajadores,
                v => new { v.TenantId, VisitaId = v.Id }, vt => new { vt.TenantId, vt.VisitaId },
                (v, vt) => new FinDeVisitaDeTrabajador { TenantId = vt.TenantId, TrabajadorId = vt.TrabajadorId, FechaFin = v.FechaFin });
}
