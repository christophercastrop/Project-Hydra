using CaeManager.Application.Comunicaciones.LecturaVega;
using CaeManager.Domain.Comunicaciones;

namespace CaeManager.Application.Comunicaciones.Queries.ObtenerRepartoAdjuntos;

/// <summary>
/// Lo que el reparto enseña de la lectura que Vega guardó de un adjunto de entrada (DN-K, D2 y D3, 2026-11-22). El estado no se
/// guarda: se deriva al leer, con <see cref="DerivacionLecturaVega"/>.
/// </summary>
public enum EstadoLecturaVega
{
    /// <summary>Vega lo da por documentación CAE, con confianza suficiente y con un dueño único por DNI o CIF.</summary>
    Cae,

    /// <summary>Vega lo da por no CAE, con confianza suficiente.</summary>
    NoCae,

    /// <summary>Confianza baja o sin dueño único: lo decide una persona, que elige el Trabajador. Nunca se ofrecen candidatos por nombre.</summary>
    Dudoso
}

/// <summary>
/// La lectura derivada de un adjunto. El tipo y el dueño solo viajan en el estado <see cref="EstadoLecturaVega.Cae"/>: en el
/// dudoso no se propone nada, porque lo propuesto con poca confianza o sin dueño único sería un candidato por nombre disfrazado.
/// <paramref name="TipoDetectado"/> es texto libre de la IA sacado del contenido de un tercero: se muestra como sugerencia de
/// sistema, nunca como dato verificado. <paramref name="TipoDocumentoPropuestoId"/> es el del catálogo del Tenant propietario.
/// </summary>
public sealed record LecturaVegaRepartoDto(
    EstadoLecturaVega Estado, string? TipoDetectado, Guid? TipoDocumentoPropuestoId, Guid? DuenoTrabajadorId, Guid? DuenoEmpresaId);

public static class DerivacionLecturaVega
{
    /// <summary>
    /// Sin lectura, o con la lectura fallida, no hay estado: el adjunto se ve como antes de que existiera la lectura (D1).
    /// «No CAE» exige confianza de <see cref="LectorVegaAdjunto.UmbralConfianzaSugerencia"/> o más (D2); «CAE», además, un dueño único;
    /// cualquier otro caso es dudoso (D3).
    /// </summary>
    public static LecturaVegaRepartoDto? Derivar(LecturaVegaAdjunto? lectura)
    {
        if (lectura is null || lectura.Resultado != ResultadoLecturaVegaAdjunto.Leida) return null;

        var segura = lectura.Confianza >= LectorVegaAdjunto.UmbralConfianzaSugerencia;
        if (segura && lectura.EsCae == false)
            return new LecturaVegaRepartoDto(EstadoLecturaVega.NoCae, null, null, null, null);
        if (segura && lectura.EsCae == true && lectura.TieneDuenoUnico)
            return new LecturaVegaRepartoDto(
                EstadoLecturaVega.Cae, lectura.TipoDetectado, lectura.TipoDocumentoPropuestoId,
                lectura.DuenoTrabajadorId, lectura.DuenoEmpresaId);

        return new LecturaVegaRepartoDto(EstadoLecturaVega.Dudoso, null, null, null, null);
    }
}
