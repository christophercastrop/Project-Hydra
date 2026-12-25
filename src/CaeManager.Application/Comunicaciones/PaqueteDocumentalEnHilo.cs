using CaeManager.Application.Visitas.Queries.ObtenerPaqueteDocumentalVisita;
using CaeManager.Domain.Comunicaciones;

namespace CaeManager.Application.Comunicaciones;

/// <summary>
/// El paquete documental que TALVEG adjunta por sí mismo al hilo al crear una Visita: cómo se reconoce y qué rol lo obtiene.
/// La usan la descarga y el análisis para «Actualizar documentación», que deciden si se accede a su contenido, y el detalle
/// del hilo, que solo dice si lleva enlace.
/// </summary>
internal static class PaqueteDocumentalEnHilo
{
    /// <summary>
    /// Saliente y con el dominio reservado de <see cref="RemitentesSinEnvioReal.DominioReservado"/>, que solo escribe TALVEG.
    /// Un correo entrante que diga venir de ese dominio no es el paquete.
    /// </summary>
    public static bool LoLleva(DireccionMensaje direccion, string remitente) =>
        direccion == DireccionMensaje.Saliente
        && remitente.EndsWith(RemitentesSinEnvioReal.DominioReservado, StringComparison.Ordinal);

    /// <summary>
    /// Los mismos roles que obtienen el paquete desde la Visita. Sin rol efectivo no se obtiene, tampoco en una Sesión
    /// Privilegiada: en el hilo la descarga no entrega nada sin rol.
    /// </summary>
    public static bool LoObtiene(string? rol) =>
        rol is not null && ObtenerPaqueteDocumentalVisitaQueryHandler.RolesQueObtienenElPaquete.Contains(rol);
}
