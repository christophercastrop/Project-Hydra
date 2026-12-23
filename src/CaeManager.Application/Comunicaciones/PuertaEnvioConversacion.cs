using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.Commands.AprobarRecordatorioConversacion;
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
/// Exige las dos cosas que exige un mensaje nuevo: ver la conversación y poder enviar por el buzón o la línea de salida. Son
/// distintas: al cambiar el Cliente empresarial de un hilo, su buzón sigue siendo el que era. Una conexión general, sin
/// Cliente empresarial, la usa cualquiera que vea la conversación.
/// </para>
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

    public static readonly Error CambiosSinGuardar = Error.Crear(
        "Conversacion.CambiosSinGuardar",
        "Hay cambios sin guardar y el mensaje no ha salido. Recarga la página y vuelve a enviarlo.");

    public static readonly Error VinculadaAOtra = Error.Crear(
        "Conversacion.VinculadaAOtra",
        "Esta conversación se vinculó a otra y sus mensajes están allí. Responde desde la otra conversación.");

    public static readonly Error BuzonFueraDeCartera = Error.Crear(
        "Conversacion.BuzonFueraDeCartera",
        "El buzón de esta conversación es de un Cliente que no tienes asignado, así que no puedes enviar desde él.");

    public static readonly Error LineaFueraDeCartera = Error.Crear(
        "ConversacionWhatsApp.LineaFueraDeCartera",
        "La línea de WhatsApp de esta conversación es de un Cliente que no tienes asignado, así que no puedes enviar desde ella.");

    public static readonly Error BuzonCambioAntesDeEnviar = Error.Crear(
        "Conversacion.BuzonCambioAntesDeEnviar",
        "El buzón elegido ha dejado de corresponder a esta conversación y el mensaje no ha salido. Vuelve a enviarlo.");

    public static readonly Error BuzonNoDisponible = Error.Crear(
        "Conversacion.ConexionNoDisponible", "El buzón conectado a esta conversación no está disponible.");

    /// <summary>
    /// En este orden: existe y es visible con lo guardado (un único error, para no revelar que existe), no se vinculó a
    /// otra, el buzón o la línea de salida está en la cartera, el circuito no tiene nada sin guardar, la conversación cargada
    /// es la guardada, canal y ventana. Devuelve la conversación con la que se decide el resto del envío. Al migrar a correo la
    /// salida no es la conexión de la conversación: el buzón elegido se comprueba antes de enviar.
    /// </summary>
    public static async Task<Result<Conversacion>> AbrirAsync(
        IConversacionRepository conversaciones, IConexionIntegracionRepository conexiones, IAlcanceDatosService alcanceDatos,
        Guid conversacionId, ViaEnvioConversacion via, CancellationToken cancellationToken)
    {
        var guardada = await alcanceDatos.ObtenerAnclaVisibleAsync(conversaciones, conversacionId, cancellationToken);
        if (guardada is null)
            return Result.Fallo<Conversacion>(NoEncontrada);
        if (guardada.Absorbida)
            return Result.Fallo<Conversacion>(VinculadaAOtra);
        if (via != ViaEnvioConversacion.MigracionACorreo && guardada.ConexionIntegracionId is { } conexionId)
        {
            var salida = await ComprobarSalidaAsync(conexiones, alcanceDatos, guardada, conexionId, via, cancellationToken);
            if (salida.EsFallido)
                return Result.Fallo<Conversacion>(salida.Error);
        }

        var conversacion = await conversaciones.ObtenerActualPorIdAsync(conversacionId, cancellationToken);
        if (conversacion is null)
            return Result.Fallo<Conversacion>(NoEncontrada);

        var momento = ComprobarCargadaYMomento(conversaciones.HayCambiosPendientes(), guardada, conversacion, via);
        return momento.EsFallido ? Result.Fallo<Conversacion>(momento.Error) : Result.Exito(conversacion);
    }

    /// <summary>
    /// Por qué no sale un recordatorio cuando la conversación cambió mientras se decidía. <see cref="AbrirAsync"/> lee dos veces
    /// y solo ve que no es la misma versión: si lo que entró en medio fue la respuesta, el motivo es que la espera terminó. Se
    /// vuelve a leer lo guardado y se decide en el orden de <see cref="ComprobarAntesDeEnviarAsync"/>: la conversación sigue
    /// siendo visible, no se vinculó a otra, su buzón está en la cartera y, solo entonces, la vigencia. Un
    /// <paramref name="motivo"/> que no sea <see cref="CambioAntesDeEnviar"/> se devuelve tal cual, y también ese si el
    /// recordatorio sigue vigente o no hay ninguno que juzgar.
    /// </summary>
    public static async Task<Error> PrecisarCambioAsync(
        IConversacionRepository conversaciones, IConexionIntegracionRepository conexiones, IAlcanceDatosService alcanceDatos,
        Guid conversacionId, PropuestaRecordatorioConversacion? recordatorio, Error motivo, CancellationToken cancellationToken)
    {
        if (motivo.Codigo != CambioAntesDeEnviar.Codigo)
            return motivo;

        var guardada = await alcanceDatos.ObtenerAnclaVisibleAsync(conversaciones, conversacionId, cancellationToken);
        if (guardada is null)
            return NoEncontrada;
        if (guardada.Absorbida)
            return VinculadaAOtra;
        if (guardada.ConexionIntegracionId is { } conexionId)
        {
            var salida = await ComprobarSalidaAsync(
                conexiones, alcanceDatos, guardada, conexionId, ViaEnvioConversacion.Correo, cancellationToken);
            if (salida.EsFallido)
                return salida.Error;
        }

        return recordatorio is null || recordatorio.SigueVigentePara(guardada.Estado, guardada.EstadoDesdeUtc)
            ? motivo
            : AprobarRecordatorioConversacionCommandHandler.ErrorYaNoAplica;
    }

    /// <summary>
    /// La misma decisión otra vez, justo antes de llamar al proveedor: todo lo de <see cref="AbrirAsync"/> con lo guardado y
    /// con la autorización recalculada, el recordatorio (si lo que sale es uno) sigue vigente y la conexión
    /// <paramref name="conexionId"/>, por la que sale, sigue operativa. Tampoco aquí admite nada sin guardar: el envío guarda la
    /// credencial que renueva al pedir el token (<see cref="AccesoGraphService.ObtenerAccessTokenVigenteYGuardarAsync"/>).
    /// </summary>
    public static async Task<Result> ComprobarAntesDeEnviarAsync(
        IConversacionRepository conversaciones, IConexionIntegracionRepository conexiones, IAlcanceDatosService alcanceDatos,
        MemoriasDeAutorizacion memorias, Conversacion conversacion, Guid conexionId, ViaEnvioConversacion via,
        PropuestaRecordatorioConversacion? recordatorio, CancellationToken cancellationToken)
    {
        // El alcance y el Producto Contratado se memoizan durante el comando: sin esto se repetiría la primera respuesta.
        memorias.Descartar();
        using var ambito = AmbitoComunicacionesSoloInbound.Fijar(await memorias.VolverAAcotarComunicacionesAsync(cancellationToken));

        var guardada = await alcanceDatos.ObtenerAnclaVisibleAsync(conversaciones, conversacion.Id, cancellationToken);
        if (guardada is null)
            return Result.Fallo(NoEncontrada);
        if (guardada.Absorbida)
            return Result.Fallo(VinculadaAOtra);
        var salida = await ComprobarSalidaAsync(conexiones, alcanceDatos, guardada, conexionId, via, cancellationToken);
        if (salida.EsFallido)
            return salida;

        // Antes que la versión: si la otra parte ya contestó, el motivo es ese y el recordatorio se descarta, no se reintenta.
        if (recordatorio is not null && !recordatorio.SigueVigentePara(guardada.Estado, guardada.EstadoDesdeUtc))
            return Result.Fallo(AprobarRecordatorioConversacionCommandHandler.ErrorYaNoAplica);

        var momento = ComprobarCargadaYMomento(conversaciones.HayCambiosPendientes(), guardada, conversacion, via);
        if (momento.EsFallido)
            return momento;

        if (await conexiones.SigueOperativaVerificadaAsync(conexionId, DateTime.UtcNow, cancellationToken))
            return Result.Exito();
        return Result.Fallo(via == ViaEnvioConversacion.WhatsApp ? LineaNoDisponible : ErroresBuzonSinVerificar.Crear());
    }

    public static readonly Error LineaNoDisponible = Error.Crear(
        "ConversacionWhatsApp.LineaNoDisponible", "La línea de WhatsApp de esta conversación no está disponible.");

    /// <summary>
    /// El buzón o la línea de salida está en la cartera de quien envía. Al migrar a correo, además, el buzón que se eligió
    /// sigue siendo del Cliente empresarial de la conversación o general, y no es el personal de nadie.
    /// </summary>
    private static async Task<Result> ComprobarSalidaAsync(
        IConexionIntegracionRepository conexiones, IAlcanceDatosService alcanceDatos, AnclaGuardadaConversacion conversacion,
        Guid conexionId, ViaEnvioConversacion via, CancellationToken cancellationToken)
    {
        var conexion = await conexiones.ObtenerAnclaGuardadaAsync(conexionId, cancellationToken);
        if (conexion is null)
            return Result.Fallo(via == ViaEnvioConversacion.WhatsApp ? LineaNoDisponible : BuzonNoDisponible);

        if (via == ViaEnvioConversacion.MigracionACorreo
            && (conexion.GestorPropietarioId is not null
                || (conexion.ClienteEmpresarialId is not null && conexion.ClienteEmpresarialId != conversacion.ClienteEmpresarialId)))
            return Result.Fallo(BuzonCambioAntesDeEnviar);

        // Si es el buzón personal de otra persona, la conversación tampoco es visible y no se llega aquí.
        if (await alcanceDatos.ClienteOpcionalVisibleAsync(conexion.ClienteEmpresarialId, cancellationToken))
            return Result.Exito();
        return Result.Fallo(via == ViaEnvioConversacion.WhatsApp ? LineaFueraDeCartera : BuzonFueraDeCartera);
    }

    private static Result ComprobarCargadaYMomento(
        bool hayCambiosAjenos, AnclaGuardadaConversacion guardada, Conversacion conversacion, ViaEnvioConversacion via)
    {
        // Lo pendiente del circuito, en esta conversación o en cualquier otra cosa, no se relee, para no perderlo, y tampoco se
        // envía con ello: el guardado que registra el mensaje, o el que aprueba el recordatorio, lo volcaría sin que nadie lo
        // hubiera decidido.
        if (hayCambiosAjenos)
            return Result.Fallo(CambiosSinGuardar);

        // Alguien la guardó después de cargarla: el mensaje se habría decidido sin verlo y su registro chocaría con el token
        // de concurrencia.
        if (conversacion.Version != guardada.Version)
            return Result.Fallo(CambioAntesDeEnviar);

        var canal = ComprobarCanal(conversacion, via);
        return canal.EsFallido ? canal : ComprobarVentana(conversacion, via);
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