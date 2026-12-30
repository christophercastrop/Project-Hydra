using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Integraciones;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Common;
using CaeManager.Domain.Integraciones;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CaeManager.Application.Comunicaciones.Commands.MigrarConversacionACorreo;

/// <summary>
/// Fallback de canal (Project-Hydra-Negocio/tecnico/docs/COMUNICACIONES.md § 16.5): la ventana de servicio
/// de WhatsApp (24 h desde el último entrante) ya cerró, así que el envío
/// libre por ese canal está bloqueado — en vez del bloqueo seco, el gestor
/// puede continuar la MISMA conversación por correo. No hay ningún hilo de
/// Graph que preservar (la conversación nació en WhatsApp), así que se envía
/// un mensaje nuevo, no una respuesta — mismo patrón que
/// <c>EnviarMensajeNuevoCommand</c>, pero añadiendo el mensaje a la
/// <see cref="Conversacion"/> ya existente en vez de crear una nueva.
///
/// Deliberadamente no toca <see cref="Conversacion.ConexionIntegracionId"/>:
/// sigue apuntando a la línea de WhatsApp, así que la ingesta de webhook
/// sigue sumando entrantes de WhatsApp a este mismo hilo con normalidad.
/// Limitación conocida y aceptada: una respuesta del cliente a ESTE correo
/// no threadea de vuelta a la conversación todavía — eso exige el
/// Conversation Matching Engine (§ 13.2, paso 4, sin construir).
/// </summary>
[AreaDelEncargo("Comunicaciones")]
/// <param name="RespuestaSugeridaId">La sugerencia de Vega que insertó el redactor, si la hay; la valida el servidor (issue #2007).</param>
public record MigrarConversacionACorreoCommand(
    Guid ConversacionId, string EmailDestino, string CuerpoHtml, Guid? RespuestaSugeridaId = null) : ICommand;

public class MigrarConversacionACorreoCommandValidator : AbstractValidator<MigrarConversacionACorreoCommand>
{
    public MigrarConversacionACorreoCommandValidator()
    {
        RuleFor(c => c.CuerpoHtml)
            .Must(texto => texto is null || VariablesPlantillaRespuesta.Pendientes(texto).Count == 0)
            .WithMessage("Completa las variables de la plantilla antes de enviar.");
        RuleFor(c => c.ConversacionId).NotEmpty().WithMessage("La migración debe indicar una conversación.");
        RuleFor(c => c.EmailDestino).NotEmpty().EmailAddress().WithMessage("Indica un correo de destino válido.");
        RuleFor(c => c.CuerpoHtml).NotEmpty().WithMessage("El mensaje no puede estar vacío.");
    }
}

/// <summary>
/// Quién puede, que la ventana de WhatsApp haya cerrado y el Cliente empresarial con el que se elige el buzón los decide
/// <see cref="PuertaEnvioConversacion"/> con lo guardado, al empezar y otra vez justo antes de llamar a Graph. Esa segunda
/// vez comprueba también que el buzón elegido siga siendo de ese Cliente empresarial o general, y no uno personal.
/// En cuanto Graph acepta el correo lo registra <see cref="RegistroEnvioAceptado"/>, que no devuelve error: repetir la
/// migración lo enviaría otra vez.
/// </summary>
public class MigrarConversacionACorreoCommandHandler(
    IConversacionRepository conversacionRepositorio,
    IComunicacionesQueryContext comunicaciones,
    IIntegracionesQueryContext integracionesContext,
    IConexionIntegracionRepository conexionRepositorio,
    IAlcanceDatosService alcanceDatos,
    IMicrosoft365GraphClient graphClient,
    AccesoGraphService accesoGraph,
    IResolucionParticipanteConversacionService resolucionParticipante,
    IUnitOfWork unitOfWork,
    IRegistroExportacionService registroSalida,
    MemoriasDeAutorizacion memorias,
    IActorAuditoria actorAuditoria,
    ITenantActual tenantActual,
    IDescarteCambiosPendientes descarteCambios,
    ITransaccionDeComando transaccion,
    ILogger<MigrarConversacionACorreoCommandHandler>? logger = null,
    RellenoMacroRespuesta? relleno = null)
    : IRequestHandler<MigrarConversacionACorreoCommand, Result>
{
    /// <summary>
    /// Para identificar al destinatario en cada intento de registro. Es accesorio: ni gastándolo en todos los intentos agota
    /// <see cref="RegistroEnvioAceptado.Tope"/>, que es el de guardar el mensaje.
    /// </summary>
    private static readonly TimeSpan TopeDeLaIdentificacion = TimeSpan.FromSeconds(3);

    public async Task<Result> Handle(MigrarConversacionACorreoCommand request, CancellationToken cancellationToken)
    {
        // Antes de autorizar nada: el registro del envío exige que el circuito siga con esta identidad.
        var autorizadoPor = await actorAuditoria.ObtenerAsync();

        var puerta = await PuertaEnvioConversacion.AbrirAsync(
            conversacionRepositorio, conexionRepositorio, alcanceDatos, request.ConversacionId, ViaEnvioConversacion.MigracionACorreo,
            cancellationToken);
        if (puerta.EsFallido)
            return Result.Fallo(puerta.Error);
        var conversacion = puerta.Valor;

        var bloqueo = await comunicaciones.ComprobarEnvioAsync(conversacion.Id, request.CuerpoHtml, cancellationToken);
        if (bloqueo.EsFallido)
            return bloqueo;

        // La respuesta sugerida del hilo de WhatsApp puede salir por correo: lleva la misma marca (issue #2007).
        // Los hilos que se miran son los de la línea de WhatsApp de la conversación.
        var origen = await comunicaciones.OrigenDelEnvioAsync(
            alcanceDatos, request.RespuestaSugeridaId, conversacion.Id, conversacion.ConexionIntegracionId, request.CuerpoHtml,
            cancellationToken, relleno);
        if (origen.EsFallido)
            return Result.Fallo(origen.Error);
        var sugerencia = origen.Valor;

        // GestorPropietarioId != null excluido a propósito — ver el mismo
        // comentario en EnviarReclamacionCommand: un buzón personal también
        // tiene ClienteId null, y la migración a correo debe salir por un
        // buzón compartido del tenant, nunca por el personal de un gestor.
        var conexionId = await integracionesContext.ConexionesIntegracion
            .Where(c => c.Proveedor == ProveedorIntegracion.Microsoft365 && c.Estado == EstadoConexionIntegracion.Habilitada)
            .Where(c => c.GestorPropietarioId == null)
            .Where(c => c.ClienteId == conversacion.ClienteId || c.ClienteId == null)
            // Buzón dedicado al Cliente de la conversación antes que el buzón general del tenant.
            .OrderByDescending(c => c.ClienteId != null)
            // Dentro de cada grupo, una verificada antes que una sin verificar: un buzón general antiguo que ha perdido la verificación no tapa a otro verificado.
            .ThenByDescending(CaeManager.Application.Integraciones.ConsultasConexionIntegracion.VerificadaVigente(DateTime.UtcNow))
            // Varios buzones generales (los compartidos del Tenant): el conectado primero, para que la elección no dependa del orden de la base de datos.
            .ThenBy(c => c.FechaConectadaUtc)
            .ThenBy(c => c.Id)
            .Select(c => (Guid?)c.Id)
            .FirstOrDefaultAsync(cancellationToken);

        if (conexionId is null)
            return Result.Fallo(Error.Crear(
                "Conversacion.SinBuzonConectado",
                "No hay ningún buzón de correo conectado — conéctalo en Integraciones antes de continuar por email."));

        var conexion = await conexionRepositorio.ObtenerActualPorIdAsync(conexionId.Value, cancellationToken);
        if (conexion is null)
            return Result.Fallo(Error.Crear(
                "Conversacion.SinBuzonConectado", "No hay ningún buzón de correo conectado."));

        // Sin la identidad del buzón verificada no se sabe qué buzón responde hoy a su dirección: no sale nada.
        if (!conexion.OperativaVerificada(DateTime.UtcNow))
            return Result.Fallo(ErroresBuzonSinVerificar.Crear());

        await registroSalida.RegistrarSalidaAsync(
            OrigenSalidaComunicacion.MigracionACorreo, conexion.Id, [request.EmailDestino], copia: null, adjuntos: null, cancellationToken);

        var tokenResultado = await accesoGraph.ObtenerAccessTokenVigenteYGuardarAsync(conexion, cancellationToken);
        if (tokenResultado.EsFallido)
            return Result.Fallo(tokenResultado.Error);

        // Puerta justo antes de enviar: la conversación y el buzón se releen de la base, lo cargado antes puede estar obsoleto.
        Error? motivo = null;
        async Task<bool> PuedeSalirAsync(CancellationToken ct)
        {
            var comprobacion = await PuertaEnvioConversacion.ComprobarAntesDeEnviarAsync(
                conversacionRepositorio, conexionRepositorio, alcanceDatos, memorias, conversacion, conexion.Id,
                ViaEnvioConversacion.MigracionACorreo, recordatorio: null, ct);
            motivo = comprobacion.EsFallido ? comprobacion.Error : null;
            return comprobacion.EsExitoso;
        }

        if (!await PuedeSalirAsync(cancellationToken))
            return Result.Fallo(motivo!);

        // La misma puerta otra vez entre crear el borrador y enviarlo: son dos llamadas a Graph.
        var envioResultado = await graphClient.EnviarNuevoMensajeAsync(
            tokenResultado.Valor, BuzonGraph.De(conexion), [request.EmailDestino], conversacion.Asunto, request.CuerpoHtml,
            adjuntos: null, PuedeSalirAsync, cancellationToken,
            contenidoIaRevisada: sugerencia?.Origen == OrigenRespuestaSugerida.Vega);
        if (envioResultado.EsFallido)
            return Result.Fallo(motivo ?? envioResultado.Error);
        var (remitente, mensajeExternoId) = (conexion.BuzonEmail, envioResultado.Valor.MensajeExternoId);
        var aceptado = new EnvioAceptado(
            "Graph", DateTime.UtcNow, autorizadoPor, conversacion.TenantId, CanalConversacion.Correo, mensajeExternoId);
        // El correo ya salió: si el guardado falla después, este es el rastro de su origen.
        var traza = (ILogger?)logger ?? NullLogger.Instance;
        OrigenContenidoEnvio.TrazarEnvioAceptado(traza, "Microsoft 365", conversacion.Id, mensajeExternoId, sugerencia);

        await new RegistroEnvioAceptado(conversacionRepositorio, comunicaciones, unitOfWork, descarteCambios, actorAuditoria, tenantActual, traza)
            .RegistrarAsync(conversacion, aceptado, async (destino, intento) =>
            {
                // De quién es la dirección depende del Cliente empresarial de la conversación: sin comparar su versión al
                // guardar puede haber cambiado, y el participante queda sin identificar.
                var (tipoOrigen, entidadRelacionadaId) = intento.SoloElMensaje
                    ? (TipoParticipanteOrigen.Desconocido, null)
                    : await ResolverParticipanteAsync(request.EmailDestino, destino, traza, intento.Tope);
                var mensaje = destino.AgregarMensaje(
                    DireccionMensaje.Saliente, aceptado.Canal, remitente, request.CuerpoHtml, intento.AceptadoEnUtc, mensajeExternoId,
                    mensajeId: intento.MensajeId);
                OrigenContenidoEnvio.RegistrarEn(mensaje, sugerencia);
                destino.AgregarParticipante(request.EmailDestino, RolParticipante.Para, tipoOrigen, entidadRelacionadaId);
            }, transaccion);
        return Result.Exito();
    }

    /// <summary>Con el correo ya fuera, no saber de quién es la dirección no impide registrarlo: el participante queda sin identificar.</summary>
    private async Task<(TipoParticipanteOrigen TipoOrigen, Guid? EntidadRelacionadaId)> ResolverParticipanteAsync(
        string email, Conversacion conversacion, ILogger traza, CancellationToken cancellationToken)
    {
        try
        {
            using var plazo = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            plazo.CancelAfter(TopeDeLaIdentificacion);
            return await resolucionParticipante.ResolverAsync(email, conversacion.ClienteId, plazo.Token);
        }
#pragma warning disable CA1031 // El mensaje ya salió: que falle la identificación no puede dejarlo sin registrar.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            traza.LogWarning(
                "No se pudo identificar al destinatario del correo enviado en la conversación {ConversacionId}. {Diagnostico}",
                conversacion.Id, DiagnosticoExcepcion.Describir(ex));
            return (TipoParticipanteOrigen.Desconocido, null);
        }
    }
}
