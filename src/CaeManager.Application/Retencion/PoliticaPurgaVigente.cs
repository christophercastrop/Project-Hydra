using CaeManager.Application.Common;
using CaeManager.Domain.Common;
using CaeManager.Domain.Retencion;

namespace CaeManager.Application.Retencion;

/// <summary>
/// Si una propuesta de purga ya creada puede avanzar con la política de retención de hoy
/// (<see cref="RetencionDatosOptions"/>). La aplican la autorización (<c>ProgramarPurgaCommand</c>) y, antes de tocar
/// nada, la ejecución (<see cref="EjecucionPurgaService"/>): la configuración puede haber cambiado desde que se detectó.
/// Descartar una propuesta no depende de esto.
/// </summary>
public static class PoliticaPurgaVigente
{
    public static readonly Error Desactivada = Error.Crear("Retencion.Desactivada",
        "La política de retención está desactivada: no se puede autorizar ni ejecutar ninguna propuesta. Puedes descartarla.");

    public static readonly Error TrabajadoresSinPlazo = Error.Crear("Retencion.TrabajadoresSinPlazo",
        "La política de retención no fija plazo para los Trabajadores: esta propuesta no se puede autorizar ni ejecutar. Puedes descartarla.");

    public static readonly Error PlazoDeTrabajadoresAlargado = Error.Crear("Retencion.PlazoAlargado",
        "El plazo de conservación de los Trabajadores es ahora más largo que al crear esta propuesta: no se puede autorizar ni ejecutar. "
        + "Descártala y vuelve a buscar datos purgables.");

    /// <summary>
    /// Por qué la propuesta no puede avanzar, o null si puede. El plazo de Documentos no se mira aquí: va por Tenant
    /// propietario y por tipo, y la ejecución lo vuelve a aplicar Documento a Documento (<see cref="CriterioPurgaDocumentos"/>).
    /// </summary>
    public static Error? Impedimento(RetencionDatosOptions opciones, SolicitudPurga solicitud, DateOnly hoy) =>
        Impedimento(opciones, solicitud.TipoDato, solicitud.FechaCorte, hoy);

    /// <summary>La misma regla para quien solo tiene los datos de la propuesta: la pantalla, que con ella deshabilita los botones.</summary>
    public static Error? Impedimento(RetencionDatosOptions opciones, TipoDatoPurgable tipoDato, DateOnly fechaCorte, DateOnly hoy)
    {
        if (!opciones.Activa) return Desactivada;
        if (tipoDato != TipoDatoPurgable.TrabajadoresDadosDeBaja) return null;
        if (opciones.PlazoDeTrabajadores is not { } anios) return TrabajadoresSinPlazo;

        // Con el plazo de hoy, el corte sería anterior al de la propuesta: alguno de los propuestos no lo ha cumplido.
        return fechaCorte > hoy.AddYears(-anios) ? PlazoDeTrabajadoresAlargado : null;
    }
}
