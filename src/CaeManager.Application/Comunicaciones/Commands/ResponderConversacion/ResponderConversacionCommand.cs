using CaeManager.Application.Common;
using CaeManager.Application.Common.Archivos;
using CaeManager.Application.Comunicaciones.Commands.AprobarRecordatorioConversacion;
using CaeManager.Application.Integraciones;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Common;
using CaeManager.Domain.Integraciones;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CaeManager.Application.Comunicaciones.Commands.ResponderConversacion;

/// <param name="VersionVista">
/// La <c>Version</c> del detalle que mostraba la pantalla al enviar: el correo responde al último entrante, así que con otro mensaje
/// saldría hacia quien nadie vio. Si la conversación ha cambiado no se envía. No es autoridad: el acceso se comprueba igual, y antes.
/// Quien responda sin una pantalla delante tiene que decir también sobre qué versión decide: no hay valor que se salte la comparación.
/// </param>
/// <param name="RespuestaSugeridaId">
/// La sugerencia de Vega que el redactor insertó, si la hay (issue #2007). El servidor la valida
/// (<see cref="OrigenContenidoEnvio.OrigenDelEnvioAsync"/>); sin ella, el origen sale de comparar el texto.
/// </param>
/// <param name="ResponderA">
/// La dirección que anunciaba la pantalla; sin ella, la de quien escribió el último entrante. Solo vale esa o una de las que el propio
/// correo pide para responder (Reply-To): cualquier otra no se envía. Es también la que se registra.
/// </param>
/// <param name="OtraDireccionVista">
/// Se ha avisado de que el correo pide la respuesta en otra dirección y se ha elegido <paramref name="ResponderA"/>. Sin ello, un
/// correo que la pide se rechaza con <see cref="DireccionesDeRespuesta.PideOtraDireccion"/>.
/// </param>
[AreaDelEncargo("Comunicaciones")]
public record ResponderConversacionCommand(
    Guid ConversacionId, string CuerpoHtml, Guid VersionVista, IReadOnlyList<AdjuntoParaEnviarDto>? Adjuntos = null, Guid? RespuestaSugeridaId = null,
    string? ResponderA = null, bool OtraDireccionVista = false)
    : ICommand
{
    /// <summary>
    /// El recordatorio que se está enviando, si lo que sale es uno: solo lo pone <c>AprobarRecordatorioConversacionCommandHandler</c>,
    /// que llama al handler directamente. La puerta vuelve a comprobar su vigencia justo antes de enviar.
    /// </summary>
    internal PropuestaRecordatorioConversacion? Recordatorio { get; init; }

    /// <summary>Solo para un recordatorio por Graph. Confirma la reserva propia en la puerta de entrega.</summary>
    internal Func<CancellationToken, Task<Result>>? IniciarEnvioReservado { get; init; }
}

public class ResponderConversacionCommandValidator : AbstractValidator<ResponderConversacionCommand>
{
    public ResponderConversacionCommandValidator()
    {
        RuleFor(c => c.CuerpoHtml)
            .Must(texto => texto is null || VariablesPlantillaRespuesta.Pendientes(texto).Count == 0)
            .WithMessage("Completa las variables de la plantilla antes de enviar.");
        RuleFor(c => c.ConversacionId).NotEmpty().WithMessage("La respuesta debe pertenecer a una conversación.");
        RuleFor(c => c.CuerpoHtml).NotEmpty().WithMessage("La respuesta no puede estar vacía.");
        RuleFor(c => c.VersionVista).NotEmpty().WithMessage("Falta la versión de la conversación a la que se responde.");

        RuleFor(c => c.ResponderA)
            .Must(direccion => direccion is null || !string.IsNullOrWhiteSpace(direccion))
            .WithMessage("Falta la dirección a la que se responde.");

        RuleFor(c => c.Adjuntos)
            .Must(a => a is null || a.Sum(x => x.Contenido.LongLength) <= LimitesAdjuntosCorreo.TamanoMaximoTotalAdjuntosBytes)
            .WithMessage("Los adjuntos no pueden superar 3 MB en total.");
    }
}

/// <summary>
/// Si la conversación tiene un buzón real conectado (P3-33,
/// ConexionIntegracionId), envía la respuesta de verdad por Graph
/// (preservando threading vía /reply) antes de persistir el mensaje — un
/// envío fallido no debe dejar un mensaje "fantasma" que el cliente nunca
/// recibió. Si no hay conexión, falla con un error claro por defecto — ver
/// <see cref="ComunicacionesRemitenteOptions"/> — salvo que el entorno haya
/// activado a propósito el remitente simulado (solo pensado para datos
/// sembrados por <c>ComunicacionesDatosPruebaSeeder</c>, nunca producción).
///
/// Envío real y registro local son dos pasos que no comparten transacción
/// (auditoría módulo 6): en cuanto Graph acepta el envío, el mensaje YA salió
/// de verdad hacia el destinatario. Devolver un fallo a partir de ahí
/// invitaría a reintentar — y un reintento volvería a enviarlo, esta vez sí
/// duplicado. Por eso lo registra <see cref="RegistroEnvioAceptado"/>, que
/// reintenta sobre la conversación releída y no devuelve error, y un adjunto
/// que no se puede guardar se traza sin perder el mensaje. Los archivos ya
/// almacenados solo se borran si se confirma que ningún mensaje los referencia;
/// ante la duda se conservan y la traza dice cuántos son.
///
/// Quién puede y con qué datos lo decide <see cref="PuertaEnvioConversacion"/>
/// con lo guardado, al empezar y otra vez justo antes de llamar a Graph.
/// </summary>
public class ResponderConversacionCommandHandler(
    IConversacionRepository repositorio,
    IComunicacionesQueryContext comunicaciones,
    IConexionIntegracionRepository conexionRepositorio,
    IAlcanceDatosService alcanceDatos,
    IMicrosoft365GraphClient graphClient,
    AccesoGraphService accesoGraph,
    IFileStorageService almacenamiento,
    GuardadoConApunte guardado,
    IOptions<ComunicacionesRemitenteOptions> opcionesRemitente,
    IUnitOfWork unitOfWork,
    ILogger<ResponderConversacionCommandHandler> logger,
    IRegistroExportacionService registroSalida,
    IDescarteCambiosPendientes descarteCambios,
    MemoriasDeAutorizacion memorias,
    IActorAuditoria actorAuditoria,
    ITenantActual tenantActual,
    ITransaccionDeComando transaccion,
    RellenoMacroRespuesta? relleno = null)
    : IRequestHandler<ResponderConversacionCommand, Result>
{
    public async Task<Result> Handle(ResponderConversacionCommand request, CancellationToken cancellationToken)
    {
        // Antes de autorizar nada: el registro del envío exige que el circuito siga con esta identidad.
        var autorizadoPor = await actorAuditoria.ObtenerAsync();

        // Ver AsignarEjecutivoConversacionCommandHandler (hallazgo N-3): sin
        // esto se podía responder en el hilo de otro gestor.
        var puerta = await PuertaEnvioConversacion.AbrirAsync(
            repositorio, conexionRepositorio, alcanceDatos, request.ConversacionId, ViaEnvioConversacion.Correo, cancellationToken);
        if (puerta.EsFallido)
            return Result.Fallo(puerta.Error);
        var conversacion = puerta.Valor;

        // La vigencia, primero: si la espera del recordatorio terminó, el motivo es ese.
        if (request.Recordatorio is { } recordatorio && !recordatorio.SigueVigentePara(conversacion))
            return Result.Fallo(AprobarRecordatorioConversacionCommandHandler.ErrorYaNoAplica);

        // La conversación se acaba de releer: un entrante guardado después de lo que se vio estaría ya en esta copia, y se respondería
        // a quien nadie vio. Con ella en la versión vista, cualquier cambio posterior lo ve la puerta antes de enviar.
        if (conversacion.Version != request.VersionVista)
            return Result.Fallo(PuertaEnvioConversacion.CambioAntesDeEnviar);

        var bloqueo = await comunicaciones.ComprobarEnvioAsync(conversacion.Id, request.CuerpoHtml, cancellationToken);
        if (bloqueo.EsFallido)
            return bloqueo;

        // Antes de enviar: la marca de contenido de IA tiene que ir ya en el correo (issue #2007).
        var origen = await comunicaciones.OrigenDelEnvioAsync(
            alcanceDatos, request.RespuestaSugeridaId, conversacion.Id, conversacion.ConexionIntegracionId, request.CuerpoHtml,
            cancellationToken, relleno);
        if (origen.EsFallido)
            return Result.Fallo(origen.Error);
        var sugerencia = origen.Valor;

        // Antes de enviar o de guardar: un adjunto que no se pudiera registrar dejaría el hilo sin lo que salió.
        var preparados = await AdjuntosParaEnviar.PrepararAsync(request.Adjuntos, almacenamiento, cancellationToken);
        if (preparados.EsFallido)
            return Result.Fallo(preparados.Error);
        request = request with { Adjuntos = preparados.Valor };

        if (conversacion.ConexionIntegracionId is { } conexionId)
        {
            var envioResultado = await EnviarPorGraphAsync(
                conversacion, conexionId, request,
                contenidoIaRevisada: sugerencia?.Origen == OrigenRespuestaSugerida.Vega, cancellationToken);
            if (envioResultado.EsFallido)
                return Result.Fallo(envioResultado.Error);
            // Sent Items no está en el recurso vigilado por la suscripción (solo
            // Inbox) — un mensaje Saliente propio nunca vuelve por webhook, así
            // que no necesita MensajeExternoId para idempotencia. El Id que da Graph
            // (solo la que pasa por borrador) va a la traza de origen.
            var aceptado = new EnvioAceptado(
                "Graph", DateTime.UtcNow, autorizadoPor, conversacion.TenantId, conversacion.Canal, MensajeExternoId: null);
            var (remitente, mensajeExternoId) = envioResultado.Valor;
            OrigenContenidoEnvio.TrazarEnvioAceptado(logger, "Microsoft 365", conversacion.Id, mensajeExternoId, sugerencia);
            await RegistrarAceptadoAsync(conversacion, aceptado, remitente, request, sugerencia);
            return Result.Exito();
        }

        if (!opcionesRemitente.Value.PermitirRemitenteSimulado)
        {
            return Result.Fallo(Error.Crear(
                "Conversacion.SinBuzonConectado",
                "Esta conversación no tiene un buzón de correo conectado — conecta un buzón de Microsoft 365 antes de responder."));
        }

        // Remitente simulado: no sale nada, así que un fallo se devuelve y se puede repetir. Los adjuntos se guardan igual
        // que en un envío real: "qué se adjuntó en este hilo" no depende de que hubiera buzón conectado.
        var mensaje = conversacion.AgregarMensaje(DireccionMensaje.Saliente, conversacion.Canal, RemitentesSinEnvioReal.Simulado, request.CuerpoHtml);
        OrigenContenidoEnvio.RegistrarEn(mensaje, sugerencia);
        foreach (var adjunto in request.Adjuntos ?? [])
            AdjuntosDeEnvioAceptado.Adjuntar(
                mensaje, adjunto, await AdjuntosDeEnvioAceptado.AlmacenarAsync(guardado, adjunto, cancellationToken));

        await unitOfWork.SaveChangesAsync(cancellationToken);
        return Result.Exito();
    }

    private async Task RegistrarAceptadoAsync(
        Conversacion conversacion, EnvioAceptado aceptado, string remitente, ResponderConversacionCommand request, RespuestaSugerida? sugerencia)
    {
        var registro = new RegistroEnvioAceptado(repositorio, comunicaciones, unitOfWork, descarteCambios, actorAuditoria, tenantActual, logger);
        var adjuntos = new AdjuntosDeEnvioAceptado(registro, aceptado, request.ConversacionId, almacenamiento, guardado, logger);
        await adjuntos.AlmacenarAsync(request.Adjuntos);

        var resultado = await registro.RegistrarAsync(conversacion, aceptado, (destino, intento) =>
        {
            var mensaje = destino.AgregarMensaje(
                DireccionMensaje.Saliente, aceptado.Canal, remitente, request.CuerpoHtml, intento.AceptadoEnUtc, mensajeId: intento.MensajeId);
            OrigenContenidoEnvio.RegistrarEn(mensaje, sugerencia);
            adjuntos.AdjuntarA(mensaje);
            return Task.CompletedTask;
        }, transaccion);
        await adjuntos.TrasRegistrarAsync(resultado);
    }

    /// <summary>Con el envío aceptado, la dirección del buzón por el que salió y el identificador de Graph, si lo da.</summary>
    private async Task<Result<(string Remitente, string? MensajeExternoId)>> EnviarPorGraphAsync(
        Conversacion conversacion, Guid conexionId, ResponderConversacionCommand request, bool contenidoIaRevisada, CancellationToken cancellationToken)
    {
        var conexion = await conexionRepositorio.ObtenerActualPorIdAsync(conexionId, cancellationToken);
        if (conexion is null || conexion.Estado != EstadoConexionIntegracion.Habilitada)
            return Result.Fallo<(string, string?)>(PuertaEnvioConversacion.BuzonNoDisponible);

        // Sin la identidad del buzón verificada no se sabe qué buzón responde hoy a su dirección: no sale nada.
        if (!conexion.OperativaVerificada(DateTime.UtcNow))
            return Result.Fallo<(string, string?)>(ErroresBuzonSinVerificar.Crear());

        // Solo entrantes de correo: el hilo puede tener también los de una conversación de WhatsApp que se vinculó a él, y su
        // identificador no es de Graph. Es la definición con la que se propone el recordatorio y se anuncia su «Para».
        // Desempate por Id con el orden de uuid de PostgreSQL: la vista de propuestas resuelve el «Para» en la base de datos.
        var ultimoMensajeEntrante = UltimoMensajeEntrante.Elegir(conversacion.Mensajes.AsQueryable().AQuienResponderia());
        if (ultimoMensajeEntrante is null)
            return Result.Fallo<(string, string?)>(Error.Crear(
                "Conversacion.SinMensajeOrigen", "No hay ningún mensaje entrante al que responder en este hilo."));

        // Una sola dirección para el registro y para el envío: la que anunció la pantalla. El cliente de Graph comprueba que es del
        // mensaje y que el correo sale solo ahí; por defecto responde a quien escribió, no a donde pida el correo.
        var destino = new DestinoRespuesta(request.ResponderA?.Trim() ?? ultimoMensajeEntrante.Remitente, request.OtraDireccionVista);

        var accessTokenResultado = await accesoGraph.ObtenerAccessTokenVigenteYGuardarAsync(conexion, cancellationToken);
        if (accessTokenResultado.EsFallido)
            return Result.Fallo<(string, string?)>(accessTokenResultado.Error);

        // Puerta justo antes de enviar: la conversación y el buzón se releen de la base, lo cargado antes puede estar obsoleto.
        Error? motivo = null;
        async Task<bool> PuedeSalirAsync(CancellationToken ct)
        {
            var comprobacion = await PuertaEnvioConversacion.ComprobarAntesDeEnviarAsync(
                repositorio, conexionRepositorio, alcanceDatos, memorias, conversacion, conexion.Id,
                ViaEnvioConversacion.Correo, request.Recordatorio, ct);
            motivo = comprobacion.EsFallido ? comprobacion.Error : null;
            return comprobacion.EsExitoso;
        }

        if (!await PuedeSalirAsync(cancellationToken))
            return Result.Fallo<(string, string?)>(motivo!);

        // La fila no se escribe hasta aquí: leer a quién se responde puede rechazar el envío, y quedaría una salida que no hubo. Va entre
        // dos comprobaciones: la primera da el motivo si ya no puede salir, y la segunda es la última antes de la entrega. El cliente no
        // entrega sin pasar por aquí. Un fallo al guardarla no sale como error del buzón: sube tal cual, sin correo.
        System.Runtime.ExceptionServices.ExceptionDispatchInfo? falloAlRegistrar = null;
        async Task<bool> ConstaYPuedeSalirAsync(CancellationToken ct)
        {
            if (!await PuedeSalirAsync(ct))
                return false;

            try
            {
                await registroSalida.RegistrarSalidaAsync(
                    OrigenSalidaComunicacion.Respuesta, conexion.Id, [destino.Direccion], copia: null, request.Adjuntos, ct);
                if (request.Recordatorio is not null)
                {
                    if (!await PuedeSalirAsync(ct)) return false;
                    if (request.IniciarEnvioReservado is not { } iniciar) return false;

                    var inicio = await iniciar(ct);
                    if (inicio.EsFallido)
                    {
                        motivo = inicio.Error;
                        return false;
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                falloAlRegistrar = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex);
                return false;
            }

            return await PuedeSalirAsync(ct);
        }

        // Responder son varias llamadas a Graph: la misma puerta otra vez justo antes del envío.
        var envioResultado = await graphClient.EnviarRespuestaAsync(
            accessTokenResultado.Valor, BuzonGraph.De(conexion), ultimoMensajeEntrante.MensajeExternoId!, destino,
            request.CuerpoHtml, request.Adjuntos, cancellationToken,
            contenidoIaRevisada: contenidoIaRevisada,
            puertaAntesDeEnviar: ConstaYPuedeSalirAsync);
        falloAlRegistrar?.Throw();
        if (envioResultado.EsFallido)
            return Result.Fallo<(string, string?)>(motivo ?? envioResultado.Error);

        return Result.Exito<(string, string?)>((conexion.BuzonEmail, envioResultado.Valor));
    }
}
