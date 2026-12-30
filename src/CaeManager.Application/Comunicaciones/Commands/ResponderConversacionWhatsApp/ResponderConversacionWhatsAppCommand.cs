using CaeManager.Application.Common;
using CaeManager.Application.Integraciones;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Integraciones;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.Logging;

namespace CaeManager.Application.Comunicaciones.Commands.ResponderConversacionWhatsApp;

/// <summary>Texto libre — WhatsApp no lleva HTML; el composer del chat envía texto plano.</summary>
[AreaDelEncargo("Comunicaciones")]
/// <param name="VersionVista">Versión del hilo que se veía al activar el envío.</param>
/// <param name="RespuestaSugeridaId">La sugerencia de Vega que insertó el redactor, si la hay; la valida el servidor (issue #2007).</param>
public record ResponderConversacionWhatsAppCommand(Guid ConversacionId, string Texto, Guid VersionVista, Guid? RespuestaSugeridaId = null) : ICommand;

public class ResponderConversacionWhatsAppCommandValidator : AbstractValidator<ResponderConversacionWhatsAppCommand>
{
    // Límite duro de la Cloud API para el body de un mensaje de texto.
    public const int LongitudMaximaTexto = 4096;

    public ResponderConversacionWhatsAppCommandValidator()
    {
        RuleFor(c => c.Texto)
            .Must(texto => texto is null || VariablesPlantillaRespuesta.Pendientes(texto).Count == 0)
            .WithMessage("Completa las variables de la plantilla antes de enviar.");
        RuleFor(c => c.ConversacionId).NotEmpty().WithMessage("La respuesta debe pertenecer a una conversación.");
        RuleFor(c => c.VersionVista).NotEmpty().WithMessage("Falta la versión de la conversación a la que se responde.");
        RuleFor(c => c.Texto).NotEmpty().WithMessage("La respuesta no puede estar vacía.")
            .MaximumLength(LongitudMaximaTexto).WithMessage($"Un mensaje de WhatsApp no puede superar {LongitudMaximaTexto} caracteres.");
    }
}

/// <summary>
/// Command separado de <c>ResponderConversacionCommand</c> (correo) a
/// propósito: el pipeline es distinto — valida la ventana de servicio de
/// 24 h de Meta (fuera de ella solo se permiten plantillas aprobadas, no
/// soportadas en v1 → el envío libre se bloquea en servidor, no solo en la
/// UI), envía texto plano por la línea de la conversación y solo persiste
/// el mensaje si Meta lo aceptó (sin mensajes fantasma, mismo criterio que
/// el handler de correo). El wamid devuelto, si lo hay, se guarda como MensajeExternoId
/// para casar los statuses (delivered/read/failed) posteriores.
///
/// Envío real y registro local no comparten transacción (auditoría módulo
/// 6): en cuanto Meta acepta el envío, devolver un fallo invitaría a
/// reintentar — y un reintento reenviaría el texto de verdad, duplicado. Por
/// eso lo registra <see cref="RegistroEnvioAceptado"/>, que reintenta sobre
/// la conversación releída y no devuelve error.
///
/// Quién puede, el canal, la ventana y el teléfono los decide
/// <see cref="PuertaEnvioConversacion"/> con lo guardado, al empezar y otra
/// vez justo antes de llamar a Meta.
/// </summary>
public class ResponderConversacionWhatsAppCommandHandler(
    IConversacionRepository conversacionRepositorio,
    IComunicacionesQueryContext comunicaciones,
    IConexionIntegracionRepository conexionRepositorio,
    ILineaWhatsAppRepository lineaRepositorio,
    IAlcanceDatosService alcanceDatos,
    IWhatsAppCloudApiClient whatsAppClient,
    IUnitOfWork unitOfWork,
    ILogger<ResponderConversacionWhatsAppCommandHandler> logger,
    IRegistroExportacionService registroSalida,
    IDescarteCambiosPendientes descarteCambios,
    MemoriasDeAutorizacion memorias,
    IActorAuditoria actorAuditoria,
    ITenantActual tenantActual,
    ITransaccionDeComando transaccion,
    RellenoMacroRespuesta? relleno = null)
    : IRequestHandler<ResponderConversacionWhatsAppCommand, Result>
{
    public async Task<Result> Handle(ResponderConversacionWhatsAppCommand request, CancellationToken cancellationToken)
    {
        // Antes de autorizar nada: el registro del envío exige que el circuito siga con esta identidad.
        var autorizadoPor = await actorAuditoria.ObtenerAsync();

        // Mismo guard N-3 que el resto de handlers de Comunicaciones: sin
        // esto se podía responder en el hilo de otro gestor.
        var puerta = await PuertaEnvioConversacion.AbrirAsync(
            conversacionRepositorio, conexionRepositorio, alcanceDatos, request.ConversacionId, ViaEnvioConversacion.WhatsApp,
            cancellationToken);
        if (puerta.EsFallido)
            return Result.Fallo(puerta.Error);
        var conversacion = puerta.Valor;
        // La puerta comprueba los cambios posteriores a esta lectura. También importa lo que se vio antes de abrirla.
        if (conversacion.Version != request.VersionVista)
            return Result.Fallo(PuertaEnvioConversacion.CambioAntesDeEnviar);

        // La puerta ya exige los dos en esta vía.
        var telefono = conversacion.TelefonoContacto!;
        var conexionId = conversacion.ConexionIntegracionId!.Value;

        var conexion = await conexionRepositorio.ObtenerActualPorIdAsync(conexionId, cancellationToken);
        if (conexion is null || conexion.Estado != EstadoConexionIntegracion.Habilitada)
            return Result.Fallo(PuertaEnvioConversacion.LineaNoDisponible);

        var linea = await lineaRepositorio.ObtenerPorConexionAsync(conexion.Id, cancellationToken);
        if (linea is null)
            return Result.Fallo(PuertaEnvioConversacion.LineaNoDisponible);

        var bloqueo = await comunicaciones.ComprobarEnvioAsync(conversacion.Id, request.Texto, cancellationToken);
        if (bloqueo.EsFallido)
            return bloqueo;
        // WhatsApp no tiene cabeceras: el origen queda solo en el Mensaje (issue #2007).
        var origen = await comunicaciones.OrigenDelEnvioAsync(
            alcanceDatos, request.RespuestaSugeridaId, conversacion.Id, conexion.Id, request.Texto, cancellationToken, relleno);
        if (origen.EsFallido)
            return Result.Fallo(origen.Error);
        var sugerencia = origen.Valor;
        await registroSalida.RegistrarSalidaAsync(
            OrigenSalidaComunicacion.RespuestaWhatsApp, conexion.Id, [telefono], copia: null, adjuntos: null, cancellationToken);

        var sigueAbierta = await PuertaEnvioConversacion.ComprobarAntesDeEnviarAsync(
            conversacionRepositorio, conexionRepositorio, alcanceDatos, memorias, conversacion, conexion.Id,
            ViaEnvioConversacion.WhatsApp, recordatorio: null, cancellationToken);
        if (sigueAbierta.EsFallido)
            return sigueAbierta;

        var envio = await whatsAppClient.EnviarTextoAsync(
            linea.TokenAcceso, linea.PhoneNumberId, telefono, request.Texto, cancellationToken);
        if (envio.EsFallido)
            return Result.Fallo(envio.Error);

        var aceptado = new EnvioAceptado(
            "WhatsApp", DateTime.UtcNow, autorizadoPor, conversacion.TenantId, CanalConversacion.WhatsApp, envio.Valor);
        await new RegistroEnvioAceptado(conversacionRepositorio, comunicaciones, unitOfWork, descarteCambios, actorAuditoria, tenantActual, logger)
            .RegistrarAsync(conversacion, aceptado, (destino, intento) =>
            {
                var mensaje = destino.AgregarMensaje(
                    DireccionMensaje.Saliente, aceptado.Canal, linea.NumeroTelefono, request.Texto, intento.AceptadoEnUtc, envio.Valor,
                    mensajeId: intento.MensajeId);
                mensaje.ActualizarEstadoEntrega(EstadoEntregaMensaje.Enviado);
                OrigenContenidoEnvio.RegistrarEn(mensaje, sugerencia);
                return Task.CompletedTask;
            }, transaccion);

        return Result.Exito();
    }
}
