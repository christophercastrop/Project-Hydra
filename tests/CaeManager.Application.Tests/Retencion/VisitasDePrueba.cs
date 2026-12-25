using CaeManager.Application.Retencion;
using CaeManager.Application.Visitas;
using CaeManager.Domain.Trabajadores;
using CaeManager.Domain.Visitas;

namespace CaeManager.Application.Tests.Retencion;

/// <summary>Las Visitas que reciben los dos criterios de purga, pasadas por la misma proyección que usa la aplicación.</summary>
internal static class VisitasDePrueba
{
    public static IQueryable<FinDeVisitaDeTrabajador> Ninguna => Array.Empty<FinDeVisitaDeTrabajador>().AsQueryable();

    public static Visita Hasta(DateOnly fechaFin) => new(Guid.NewGuid(), fechaFin.AddDays(-2), fechaFin, null);

    public static Visita Cancelada(DateOnly fechaFin)
    {
        var visita = Hasta(fechaFin);
        visita.Cancelar(new DateTime(2021, 1, 1, 0, 0, 0, DateTimeKind.Utc), "Se anula la entrada.");
        return visita;
    }

    public static Visita EnPapelera(DateOnly fechaFin)
    {
        var visita = Hasta(fechaFin);
        visita.MarcarComoEliminado(Guid.NewGuid());
        return visita;
    }

    /// <summary>La Visita con esos Trabajadores incluidos; sin ninguno, es la Visita de la que se quitó a quien estaba.</summary>
    public static IQueryable<FinDeVisitaDeTrabajador> Con(this Visita visita, params Trabajador[] incluidos) =>
        FinesDeVisitaDeTrabajadores.De(
            new[] { visita }.AsQueryable(),
            incluidos.Select(t => new VisitaTrabajador(visita.Id, t.Id)).ToArray().AsQueryable());
}
