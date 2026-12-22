using CaeManager.Application.Common;
using CaeManager.Application.Integraciones;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Integraciones;

namespace CaeManager.Application.Comunicaciones;

/// <summary>Por dónde sale el mensaje que una persona envía en una conversación existente.</summary>
internal enum ViaEnvioConversacion
{
    /// <summary>Respuesta por correo; también el recordatorio aprobado, que sale por el mismo camino.</summary>
    Correo,

    /// <summary>Respuesta libre por la línea de WhatsApp, dentro de la ventana de servicio de 24 horas.</summary>
    WhatsApp,

    /// <summary>Seguir por correo una conversación de WhatsApp con la ventana ya cerrada.</summary>
    MigracionACorreo
}

/// <summary>
/// La única puerta por la que una persona envía un mensaje en una conversación existente (responder por correo, por
/// WhatsApp, migrar a correo y aprobar un recordatorio). Autoriza y decide con <b>lo guardado en la base</b>: en Blazor
/// Server el contexto de datos vive lo que el circuito, y con la conversación que ya tenía cargada seguía enviando quien
/// había perdido el acceso porque otra persona cambió el Cliente empresarial del hilo.
///
/// <para>
/// <see cref="AbrirAsync"/> va lo primero, antes de guardar o de preparar nada; <see cref="ComprobarAntesDeEnviarAsync"/>,
/// pegada a la llamada al proveedor. La llamada externa no comparte transacción con la base: un cambio que se guarde entre
/// la última comprobación y la aceptación del proveedor no se ve. Los envíos sin persona (acuse automático del buzón y
/// autorrespuesta de triaje de WhatsApp) no pasan por aquí: no hay a quién autorizar.
/// </para>
/// </summary>
internal static class PuertaEnvioConversacion
{
    public static readonly Error NoEncontrada = Error.Crear("Conversacion.NoEncontrada", "No encontramos esta conversación.");

    public static readonly Error CambioAntesDeEnviar = Error.Crear(
        "Conversacion.CambioAntesDeEnviar",
        "La conversación ha cambiado y el mensaje no ha salido. Revísala y vuelve a enviarlo.");

    /// <summary>
    /// En este orden: existe y es visible con lo guardado (un único error, para no revelar que existe), la conversación
    /// cargada es la guardada, canal y ventana. Devuelve la conversación con la que se decide el resto del envío.
    /// </summary>
    public static async Task<Result<Conversacion>> AbrirAsync(
        IConversacionRepository conversaciones, IAlcanceDatosService alcanceDatos, Guid conversacionId, ViaEnvioConversacion via,
        CancellationToken cancellationToken)
    {
        var guardada = await VisibleConLoGuardadoAsync(conversaciones, alcanceDatos, conversacionId, cancellationToken);
        if (guardada is null)
            return Result.Fallo<Conversacion>(NoEncontrada);

        var conversacion = await conversaciones.ObtenerActualPorIdAsync(conversacionId, cancellationToken);
        if (conversacion is null)
            return Result.Fallo<Conversacion>(NoEncontrada);

        // Solo difiere si el circuito tiene cambios sin guardar en esta conversación (no se releen, para no perderlos) o si
        // alguien la guardó entre las dos lecturas. Enviar entonces dejaría el mensaje fuera y su registro chocaría con el
        // token de concurrencia.
        if (conversacion.Version != guardada.Version)
            return Result.Fallo<Conversacion>(CambioAntesDeEnviar);

        var canalYVentana = ComprobarCanalYVentana(conversacion, via);
        return canalYVentana.EsFallido ? Result.Fallo<Conversacion>(canalYVentana.Error) : Result.Exito(conversacion);
    }

    /// <summary>
    /// La misma decisión otra vez, justo antes de llamar al proveedor: sigue visible con lo guardado y con el alcance
    /// recalculado, nadie ha cambiado la conversación desde que se abrió, la ventana no ha vencido y la conexión por la que
    /// sale sigue operativa.
    /// </summary>
    public static async Task<Result> ComprobarAntesDeEnviarAsync(
        IConversacionRepository conversaciones, IConexionIntegracionRepository conexiones, IAlcanceDatosService alcanceDatos,
        IInvalidadorAlcance? invalidadorAlcance, Conversacion conversacion, Guid conexionId, ViaEnvioConversacion via,
        CancellationToken cancellationToken)
    {
        // El alcance se memoiza durante el comando: sin esto se repetiría la respuesta de la primera comprobación.
        invalidadorAlcance?.Invalidar();
        var guardada = await VisibleConLoGuardadoAsync(conversaciones, alcanceDatos, conversacion.Id, cancellationToken);
        if (guardada is null)
            return Result.Fallo(NoEncontrada);
        if (conversacion.Version != guardada.Version)
            return Result.Fallo(CambioAntesDeEnviar);

        var canalYVentana = ComprobarCanalYVentana(conversacion, via);
        if (canalYVentana.EsFallido)
            return canalYVentana;

        if (await conexiones.SigueOperativaVerificadaAsync(conexionId, DateTime.UtcNow, cancellationToken))
            return Result.Exito();
        return Result.Fallo(via == ViaEnvioConversacion.WhatsApp ? LineaNoDisponible : ErroresBuzonSinVerificar.Crear());
    }

    public static readonly Error LineaNoDisponible = Error.Crear(
        "ConversacionWhatsApp.LineaNoDisponible", "La línea de WhatsApp de esta conversación no está disponible.");

    private static async Task<AnclaGuardadaConversacion?> VisibleConLoGuardadoAsync(
        IConversacionRepository conversaciones, IAlcanceDatosService alcanceDatos, Guid conversacionId, CancellationToken cancellationToken)
    {
        var guardada = await conversaciones.ObtenerAnclaGuardadaAsync(conversacionId, cancellationToken);
        return guardada is not null && await alcanceDatos.ConversacionVisibleAsync(
            guardada.ClienteId, guardada.EmpresaId, guardada.ConexionIntegracionId, cancellationToken)
            ? guardada
            : null;
    }

    private static Result ComprobarCanalYVentana(Conversacion conversacion, ViaEnvioConversacion via)
    {
        var canal = ComprobarCanal(conversacion, via);
        if (canal.EsFallido)
            return canal;

        // Lo que haya que comprobar de la conversación antes de dar por bueno el momento del envío va aquí: el canal ya es
        // el correcto y la ventana aún no se ha mirado.

        return ComprobarVentana(conversacion, via);
    }

    /// <summary>La respuesta por correo no comprueba el canal aquí: quien no tiene buzón conectado lo decide su handler.</summary>
    private static Result ComprobarCanal(Conversacion conversacion, ViaEnvioConversacion via) => via switch
    {
        ViaEnvioConversacion.WhatsApp when conversacion.Canal != CanalConversacion.WhatsApp
                                           || conversacion.TelefonoContacto is null || conversacion.ConexionIntegracionId is null =>
            Result.Fallo(Error.Crear("ConversacionWhatsApp.CanalIncorrecto", "Esta conversación no es de WhatsApp.")),
        ViaEnvioConversacion.MigracionACorreo when conversacion.Canal != CanalConversacion.WhatsApp =>
            Result.Fallo(Error.Crear("Conversacion.CanalIncorrecto", "Solo una conversación de WhatsApp puede migrar a correo.")),
        _ => Result.Exito()
    };

    private static Result ComprobarVentana(Conversacion conversacion, ViaEnvioConversacion via) => via switch
    {
        ViaEnvioConversacion.WhatsApp when !conversacion.VentanaServicioAbierta(DateTime.UtcNow) =>
            Result.Fallo(Error.Crear(
                "ConversacionWhatsApp.FueraDeVentana",
                "Han pasado más de 24 horas desde el último mensaje del contacto; WhatsApp solo permite reabrir con una plantilla aprobada.")),
        ViaEnvioConversacion.MigracionACorreo when conversacion.VentanaServicioAbierta(DateTime.UtcNow) =>
            Result.Fallo(Error.Crear(
                "Conversacion.VentanaAbierta", "La ventana de WhatsApp sigue abierta — responde por ese canal.")),
        _ => Result.Exito()
    };
}