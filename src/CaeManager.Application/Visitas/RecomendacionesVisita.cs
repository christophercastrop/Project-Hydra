using CaeManager.Application.Visitas.Queries.ObtenerDocumentacionVisita;
using CaeManager.Domain.Documentos;

namespace CaeManager.Application.Visitas;

public enum TipoRecomendacionVisita
{
    /// <summary>La Empresa o un Trabajador no tiene documentos exigidos por el Centro: faltan (Faltante, «pendiente» en pantalla).</summary>
    DocumentacionPendiente,

    /// <summary>La Empresa o un Trabajador tiene documentos exigidos por el Centro que ya vencieron (Vencido): se dice «vencida», nunca «pendiente».</summary>
    DocumentacionVencida,

    /// <summary>Un documento hoy en regla vence antes del día de entrada: el día de la Visita ya no lo estará.</summary>
    VenceAntesDeLaEntrada,

    /// <summary>Un documento en regla el día de entrada vence antes del último día de la Visita.</summary>
    VenceDuranteLaVisita,

    /// <summary>
    /// Un documento ya vencido que en este Centro sigue valiendo para acceder por la tolerancia que concede
    /// (<see cref="EstadoDocumento.EnTolerancia"/>): se dice en pasado, porque ya venció.
    /// </summary>
    VencidoEnTolerancia,

    /// <summary>Un documento que no es incidencia pero cuya fecha de vencimiento ya pasó: se dice en pasado.</summary>
    YaVencido,
}

/// <summary>
/// Una recomendación de Visita 360. <paramref name="Sujeto"/> es el nombre de la Empresa o del Trabajador tal como lo
/// trae la documentación de la Visita; <paramref name="TiposDocumento"/>, los tipos de documento afectados; y
/// <paramref name="Fecha"/>, la de vencimiento cuando la recomendación habla de un vencimiento.
/// </summary>
public sealed record RecomendacionVisita(
    TipoRecomendacionVisita Tipo, string Sujeto, IReadOnlyList<string> TiposDocumento, DateOnly? Fecha = null);

/// <summary>
/// Recomendaciones de Visita 360 (decisión de producto, 2026-10-16): solo se dan si salen de datos que ya existen,
/// nunca texto inventado. Todas se derivan de <see cref="DocumentacionVisitaDto"/>, que ya trae solo lo que el
/// Centro de la Visita exige, y de las fechas de la Visita:
/// <list type="bullet">
/// <item>documentación pendiente (Faltante) y documentación vencida (Vencido) -el mismo criterio de incidencia que
/// la pestaña de comprobación- de la Empresa o de cada Trabajador, una de cada por sujeto;</item>
/// <item>documentos hoy en regla cuya fecha de vencimiento cae antes del último día de la Visita, uno por
/// documento, distinguiendo si vence antes del día de entrada o durante la Visita;</item>
/// <item>documentos que ya vencieron sin ser incidencia (en tolerancia en este Centro, o con la fecha ya pasada),
/// dichos en pasado y nunca como «vence».</item>
/// </list>
/// Sin datos de los que salgan, la lista queda vacía y la página no pinta la sección. Una Visita cancelada o ya
/// terminada no recomienda nada: no hay entrada que preparar.
/// </summary>
public static class RecomendacionesVisita
{
    public static IReadOnlyList<RecomendacionVisita> Calcular(
        DocumentacionVisitaDto documentacion, string empresaNombre,
        DateOnly fechaInicio, DateOnly fechaFin, DateOnly hoy, bool estaCancelada)
    {
        if (estaCancelada || fechaFin < hoy) return [];

        var sujetos = new List<(string Sujeto, SeccionDocumentacionDto Seccion)> { (empresaNombre, documentacion.Empresa) };
        sujetos.AddRange(documentacion.Trabajadores.Select(t => (t.NombreCompleto, t.Documentacion)));

        var pendientes = new List<RecomendacionVisita>();
        var vencimientos = new List<RecomendacionVisita>();
        foreach (var (sujeto, seccion) in sujetos)
        {
            // «Pendiente» = falta el documento; «vencida» = lo hay y venció. Mismo criterio que las pastillas de Alertas y
            // Centros: un documento vencido nunca se dice «pendiente».
            var faltan = seccion.Documentos.Where(d => d.Estado == EstadoDocumento.Faltante).Select(d => d.TipoDocumentoNombre).Distinct().ToList();
            if (faltan.Count > 0)
                pendientes.Add(new RecomendacionVisita(TipoRecomendacionVisita.DocumentacionPendiente, sujeto, faltan));

            var vencidos = seccion.Documentos.Where(d => d.Estado == EstadoDocumento.Vencido).Select(d => d.TipoDocumentoNombre).Distinct().ToList();
            if (vencidos.Count > 0)
                pendientes.Add(new RecomendacionVisita(TipoRecomendacionVisita.DocumentacionVencida, sujeto, vencidos));

            foreach (var documento in seccion.Documentos)
            {
                if (EsIncidencia(documento))
                    continue;
                // Si el Centro exige renovarlo antes que su fecha general, manda la del Centro.
                var fecha = documento.FechaVencimiento is { } general && !(documento.VencimientoEnElCentro < general)
                    ? general
                    : documento.VencimientoEnElCentro;
                if (fecha is not { } vence || vence >= fechaFin)
                    continue;

                var tipo = documento.Estado is EstadoDocumento.EnTolerancia or EstadoDocumento.EnToleranciaMensual ? TipoRecomendacionVisita.VencidoEnTolerancia
                    : vence < hoy ? TipoRecomendacionVisita.YaVencido
                    : vence < fechaInicio ? TipoRecomendacionVisita.VenceAntesDeLaEntrada
                    : TipoRecomendacionVisita.VenceDuranteLaVisita;
                vencimientos.Add(new RecomendacionVisita(tipo, sujeto, [documento.TipoDocumentoNombre], vence));
            }
        }

        return [.. pendientes, .. vencimientos.OrderBy(r => r.Fecha)];
    }

    private static bool EsIncidencia(DocumentoVisitaItemDto documento) =>
        documento.Estado is EstadoDocumento.Vencido or EstadoDocumento.Faltante;
}
