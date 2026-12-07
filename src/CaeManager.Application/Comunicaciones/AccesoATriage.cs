using CaeManager.Application.Common;

namespace CaeManager.Application.Comunicaciones;

/// <summary>
/// Para acceder al contenido de un adjunto de correo se exige que la conversación sea visible y que
/// el rol efectivo esté en la misma lista cerrada que la bandeja de Comunicaciones, también en hilos
/// anclados. El Usuario de Cliente queda fuera, aunque el ancla corresponda a su Cliente empresarial.
/// <c>RolesDeTriajeParidadTests</c> comprueba la paridad con <c>RolesComunicaciones.Gestion</c> en Web
/// y <c>AlcanceDatosService.RolesQueVenTriaje</c> en Infrastructure. <c>AccesoAlertaCritica</c> reutiliza
/// esta lista (SEG-9, ASVS 4.0.3 V4.1.3 y V4.2.1).
/// </summary>
public static class AccesoATriage
{
    public static readonly IReadOnlySet<string> Roles = new HashSet<string>(StringComparer.Ordinal)
    {
        "Administrador", "DireccionCae", "CoordinadorCae", "GestorCae", "Consulta"
    };

    public static async Task<bool> AdjuntoAlcanzableAsync(
        IAlcanceDatosService alcanceDatos, ICurrentUserService currentUserService,
        Guid? anclaCliente, Guid? anclaEmpresa, Guid? conexionIntegracionId, CancellationToken cancellationToken)
    {
        if (!await alcanceDatos.ConversacionVisibleAsync(anclaCliente, anclaEmpresa, conexionIntegracionId, cancellationToken))
            return false;

        var rol = await currentUserService.ObtenerRolEfectivoAsync();
        return rol is not null && Roles.Contains(rol);
    }
}
