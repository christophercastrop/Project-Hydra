using CaeManager.Domain.Asignaciones;
using CaeManager.Domain.Common;
using CaeManager.Domain.Trabajadores;

namespace CaeManager.Application.Retencion;

/// <summary>
/// Qué Trabajadores han cumplido su plazo de conservación, resuelto en SQL. El plazo cuenta desde el cese, que es el
/// mismo que aplica <see cref="CriterioPurgaDocumentos"/>:
/// <list type="bullet">
/// <item>hay cese cuando el Trabajador consta de baja en su Empresa (<see cref="Trabajador.FechaBajaEmpresa"/>) o está
/// en la papelera, y no le queda ninguna Asignación activa. Terminar todas las Asignaciones no es un cese: puede seguir
/// contratado y volver a otra obra. Haber tenido alguna Asignación no es necesario;</item>
/// <item>cuenta desde la más tardía entre la baja en la Empresa, el envío a la papelera (por su día de negocio en
/// Europe/Madrid, <see cref="DiaDeNegocio"/>), la última <see cref="Asignacion.FechaBaja"/> y el fin de la última Visita
/// no cancelada en la que sigue incluido (<see cref="FinDeVisitaDeTrabajador"/>), también si es futura. La Visita solo
/// retrasa el inicio: por sí sola no es un cese;</item>
/// <item>purgable si esa fecha es ≤ corte. Un Trabajador ya anonimizado nunca lo es.</item>
/// </list>
/// Lo usan la detección, para contar y proponer, y la ejecución, que limita la selección a los identificadores
/// propuestos que siguen cumpliendo el corte. Es una expresión aparte de la de Documentos porque allí el corte es una columna de cada
/// fila; <c>CriterioPurgaTrabajadoresTests</c> comprueba que las dos coinciden en qué es un cese y desde cuándo cuenta.
/// <para>
/// No acota por Tenant propietario: lo hace quien llama, sobre las tres fuentes que pasa. La de Trabajadores tiene que
/// incluir los de la papelera.
/// </para>
/// </summary>
public static class CriterioPurgaTrabajadores
{
    public static IQueryable<Trabajador> Purgables(
        IQueryable<Trabajador> trabajadores, IQueryable<Asignacion> asignaciones,
        IQueryable<FinDeVisitaDeTrabajador> finesDeVisita, DateOnly corte)
    {
        var corteUtc = FinDelDiaEnUtc(corte);

        // «La más tardía ≤ corte» es que ninguna de las fechas que constan sea posterior al corte.
        return trabajadores
            .Where(t => t.AnonimizadoEnUtc == null)
            .Where(t => t.FechaBajaEmpresa != null || t.EliminadoEnUtc != null)
            .Where(t => t.FechaBajaEmpresa == null || t.FechaBajaEmpresa <= corte)
            .Where(t => t.EliminadoEnUtc == null || t.EliminadoEnUtc < corteUtc)
            .Where(t => !asignaciones.Any(a => a.TrabajadorId == t.Id && (a.FechaBaja == null || a.FechaBaja > corte)))
            .Where(t => !finesDeVisita.Any(f => f.TrabajadorId == t.Id && f.FechaFin > corte));
    }

    /// <summary>
    /// Primer instante posterior al día de corte, para comparar con «estrictamente menor» lo que se guarda en UTC: la
    /// medianoche de Madrid del día siguiente.
    /// </summary>
    internal static DateTime FinDelDiaEnUtc(DateOnly corte) => DiaDeNegocio.InicioEnUtc(corte.AddDays(1));
}
