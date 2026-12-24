using CaeManager.Application.Common;
using CaeManager.Domain.Trabajadores;

namespace CaeManager.Application.Trabajadores;

/// <summary>
/// La respuesta de un alta o una edición cuyo documento de identidad ya consta en el Tenant propietario, igual en todas
/// las vías. La papelera solo se nombra a quien alcanza el Tenant entero
/// (<see cref="IAlcanceDatosService.AlcanzaElTenantEnteroAsync"/>, el criterio de <c>AmbitoCargaMasiva</c>); a los demás
/// se les da el mismo mensaje que con un Trabajador activo. Nunca lleva el nombre ni la Empresa del Trabajador.
/// <para>Quien llama comprueba antes su propio alcance: aquí no se autoriza nada.</para>
/// </summary>
internal static class DocumentoIdentidadDuplicado
{
    internal const string MensajeEnPapelera = "Ya existe un Trabajador con ese documento en la papelera. Un Administrador puede restaurarlo desde Auditoría.";

    /// <summary>El mensaje si <paramref name="documento"/> (ya normalizado) consta, o <c>null</c> si está libre.</summary>
    internal static async Task<string?> ComprobarAsync(
        ITrabajadorRepository trabajadores, IAlcanceDatosService alcance, string documento, string mensajeDuplicado,
        Guid? excluirId, CancellationToken cancellationToken)
    {
        if (await trabajadores.ExisteConDniAsync(documento, excluirId, cancellationToken))
            return mensajeDuplicado;
        return await EstaEnPapeleraAsync(trabajadores, documento, cancellationToken)
            ? await MensajeDePapeleraAsync(alcance, mensajeDuplicado, cancellationToken)
            : null;
    }

    /// <summary>
    /// El mensaje cuando el índice único rechazó el guardado (<see cref="IdentidadDuplicadaException"/>): el mismo que
    /// habría dado la comprobación previa.
    /// </summary>
    internal static async Task<string> TrasChoqueAsync(
        ITrabajadorRepository trabajadores, IAlcanceDatosService alcance, string documento, string mensajeDuplicado,
        CancellationToken cancellationToken) =>
        await EstaEnPapeleraAsync(trabajadores, documento, cancellationToken)
            ? await MensajeDePapeleraAsync(alcance, mensajeDuplicado, cancellationToken)
            : mensajeDuplicado;

    private static async Task<bool> EstaEnPapeleraAsync(
        ITrabajadorRepository trabajadores, string documento, CancellationToken cancellationToken) =>
        (await trabajadores.ObtenerDnisEnPapeleraAsync([documento], cancellationToken)).Contains(documento);

    private static async Task<string> MensajeDePapeleraAsync(
        IAlcanceDatosService alcance, string mensajeDuplicado, CancellationToken cancellationToken) =>
        await alcance.AlcanzaElTenantEnteroAsync(cancellationToken) ? MensajeEnPapelera : mensajeDuplicado;
}
