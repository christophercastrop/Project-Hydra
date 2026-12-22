using CaeManager.Application.Common;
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

/// <param name="RespuestaSugeridaId">
/// La sugerencia de Vega que el redactor insertó, si la hay (issue #2007). El servidor la valida
/// (<see cref="OrigenContenidoEnvio.OrigenDelEnvioAsync"/>); sin ella, el origen sale de comparar el texto.
/// </param>
[AreaDelEncargo("Comunicaciones")]
public record ResponderConversacionCommand(
    Guid ConversacionId, string CuerpoHtml, IReadOnlyList<AdjuntoParaEnviarDto>? Adjuntos = null, Guid? RespuestaSugeridaId = null)
    : ICommand
{
    /// <summary>
    /// El recordatorio que se está enviando, si lo que sale es uno: solo lo pone <c>AprobarRecordatorioConversacionCommandHandler</c>,
    /// que llama al handler directamente. La puerta vuelve a comprobar su vigencia justo antes de enviar.
    /// </summary>
    internal PropuestaRecordatorioConversacion? Recordatorio { get; init; }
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
/// (auditoría módulo 6): si Graph acepta el envío y el SaveChangesAsync
/// posterior falla, el mensaje YA salió de verdad hacia el cliente. Devolver
/// un fallo aquí invitaría a reintentar — y un reintento volvería a
/// enviarlo, esta vez sí duplicado. Por eso ese caso concreto se admite como
/// éxito (con un diagnóstico sin datos personales en el log, para que se note y se
/// reconcilie) en vez de arriesgar un envío real duplicado.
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
    IOptions<ComunicacionesRemitenteOptions> opcionesRemitente,
    IUnitOfWork unitOfWork,
    ILogger<ResponderConversacionCommandHandler> logger,
    IRegistroExportacionService registroSalida,
    IDescarteCambiosPendientes descarteCambios,
    MemoriasDeAutorizacion memorias)
    : IRequestHandler<ResponderConversacionCommand, Result>
{
    private const string RemitenteSimuladoEmail = "equipo-cae@buzon-simulado.local";

    public async Task<Result> Handle(ResponderConversacionCommand request, CancellationToken cancellationToken)
    {
        // Ver AsignarEjecutivoConversacionCommandHandler (hallazgo N-3): sin
        // esto se podía responder en el hilo de otro gestor.
        var puerta = await PuertaEnvioConversacion.AbrirAsync(
            repositorio, conexionRepositorio, alcanceDatos, request.ConversacionId, ViaEnvioConversacion.Correo, cancellationToken);
        if (puerta.EsFallido)
            return Result.Fallo(puerta.Error);
        var conversacion = puerta.Valor;

        var bloqueo = await comunicaciones.ComprobarEnvioAsync(conversacion.Id, request.CuerpoHtml, cancellationToken);
        if (bloqueo.EsFallido)
            return bloqueo;

        // Antes de enviar: la marca de contenido de IA tiene que ir ya en el correo (issue #2007).
        var origen = await comunicaciones.OrigenDelEnvioAsync(
            alcanceDatos, request.RespuestaSugeridaId, conversacion.Id, conversacion.ConexionIntegracionId, request.CuerpoHtml,
            cancellationToken);
        if (origen.EsFallido)
            return Result.Fallo(origen.Error);
        var sugerencia = origen.Valor;

        Mensaje mensajeCreado;
        var huboEnvioReal = false;

        if (conversacion.ConexionIntegracionId is { } conexionId)
        {
            var envioResultado = await EnviarPorGraphAsync(
                conversacion, conexionId, request.CuerpoHtml, request.Adjuntos, request.Recordatorio,
                contenidoIaRevisada: sugerencia?.Origen == OrigenRespuestaSugerida.Vega, cancellationToken);
            if (envioResultado.EsFallido)
                return Result.Fallo(envioResultado.Error);
            mensajeCreado = envioResultado.Valor.Mensaje;
            huboEnvioReal = true;
            OrigenContenidoEnvio.TrazarEnvioAceptado(
                logger, "Microsoft 365", conversacion.Id, envioResultado.Valor.MensajeExternoId, sugerencia);
        }
        else if (opcionesRemitente.Value.PermitirRemitenteSimulado)
        {
            mensajeCreado = conversacion.AgregarMensaje(DireccionMensaje.Saliente, conversacion.Canal, RemitenteSimuladoEmail, request.CuerpoHtml);
        }
        else
        {
            return Result.Fallo(Error.Crear(
                "Conversacion.SinBuzonConectado",
                "Esta conversación no tiene un buzón de correo conectado — conecta un buzón de Microsoft 365 antes de responder."));
        }

        OrigenContenidoEnvio.RegistrarEn(mensajeCreado, sugerencia);

        // Los adjuntos se guardan en el propio storage independientemente de
        // si hubo envío real por Graph — el registro de "qué se adjuntó en
        // este hilo" no debe depender de que hubiera buzón conectado (mismo
        // criterio "sin regresión para las demos" del resto del handler).
        if (request.Adjuntos is { Count: > 0 })
            await GuardarAdjuntosAsync(mensajeCreado, request.Adjuntos, cancellationToken);

        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex) when (huboEnvioReal)
        {
            logger.LogError(
                "El mensaje se envió por Graph pero no se pudo registrar localmente en la conversación {ConversacionId}. Requiere reconciliación manual. {Diagnostico}",
                request.ConversacionId, DiagnosticoExcepcion.Describir(ex));
            descarteCambios.DescartarCambiosPendientes();
            return Result.Exito();
        }

        return Result.Exito();
    }

    private async Task GuardarAdjuntosAsync(
        Mensaje mensaje, IReadOnlyList<AdjuntoParaEnviarDto> adjuntos, CancellationToken cancellationToken)
    {
        foreach (var adjunto in adjuntos)
        {
            using var flujo = new MemoryStream(adjunto.Contenido);
            var archivoUrl = await almacenamiento.GuardarAsync(flujo, adjunto.NombreArchivo, cancellationToken);
            mensaje.AgregarAdjunto(adjunto.NombreArchivo, adjunto.TipoContenido, adjunto.Contenido.LongLength, archivoUrl);
        }
    }

    private async Task<Result<(Mensaje Mensaje, string? MensajeExternoId)>> EnviarPorGraphAsync(
        Conversacion conversacion, Guid conexionId, string cuerpoHtml, IReadOnlyList<AdjuntoParaEnviarDto>? adjuntos,
        PropuestaRecordatorioConversacion? recordatorio, bool contenidoIaRevisada, CancellationToken cancellationToken)
    {
        var conexion = await conexionRepositorio.ObtenerActualPorIdAsync(conexionId, cancellationToken);
        if (conexion is null || conexion.Estado != EstadoConexionIntegracion.Habilitada)
            return Result.Fallo<(Mensaje, string?)>(PuertaEnvioConversacion.BuzonNoDisponible);

        // Sin la identidad del buzón verificada no se sabe qué buzón responde hoy a su dirección: no sale nada.
        if (!conexion.OperativaVerificada(DateTime.UtcNow))
            return Result.Fallo<(Mensaje, string?)>(ErroresBuzonSinVerificar.Crear());

        // Solo entrantes de correo: el hilo puede tener también los de una conversación de WhatsApp que se vinculó a él, y su
        // identificador no es de Graph. El mismo filtro que RecordatoriosPropuestosPendientes.AQuienResponderia.
        // Desempate por Id con el orden de uuid de PostgreSQL: la vista de propuestas resuelve el «Para» en la base de datos.
        var ultimoMensajeEntrante = UltimoMensajeEntrante.Elegir(conversacion.Mensajes
            .Where(m => m.Direccion == DireccionMensaje.Entrante && m.Canal == CanalConversacion.Correo && m.MensajeExternoId is not null));
        if (ultimoMensajeEntrante is null)
            return Result.Fallo<(Mensaje, string?)>(Error.Crear(
                "Conversacion.SinMensajeOrigen", "No hay ningún mensaje entrante al que responder en este hilo."));

        // Solo aquí: el remitente simulado de las demos no saca nada del sistema. El destinatario
        // de un /reply es quien escribió el mensaje al que se responde.
        await registroSalida.RegistrarSalidaAsync(
            OrigenSalidaComunicacion.Respuesta, conexion.Id, [ultimoMensajeEntrante.Remitente], copia: null, adjuntos, cancellationToken);

        var accessTokenResultado = await accesoGraph.ObtenerAccessTokenVigenteAsync(conexion, cancellationToken);
        if (accessTokenResultado.EsFallido)
            return Result.Fallo<(Mensaje, string?)>(accessTokenResultado.Error);

        // Puerta justo antes de enviar: la conversación y el buzón se releen de la base, lo cargado antes puede estar obsoleto.
        Error? motivo = null;
        async Task<bool> PuedeSalirAsync(CancellationToken ct)
        {
            var comprobacion = await PuertaEnvioConversacion.ComprobarAntesDeEnviarAsync(
                repositorio, conexionRepositorio, alcanceDatos, memorias, conversacion, conexion.Id,
                ViaEnvioConversacion.Correo, recordatorio, ct);
            motivo = comprobacion.EsFallido ? comprobacion.Error : null;
            return comprobacion.EsExitoso;
        }

        if (!await PuedeSalirAsync(cancellationToken))
            return Result.Fallo<(Mensaje, string?)>(motivo!);

        // La respuesta con marca son varias llamadas a Graph: la misma puerta otra vez justo antes del envío.
        var envioResultado = await graphClient.EnviarRespuestaAsync(
            accessTokenResultado.Valor, BuzonGraph.De(conexion), ultimoMensajeEntrante.MensajeExternoId!, cuerpoHtml, adjuntos, cancellationToken,
            contenidoIaRevisada: contenidoIaRevisada,
            puertaAntesDeEnviar: PuedeSalirAsync);
        if (envioResultado.EsFallido)
            return Result.Fallo<(Mensaje, string?)>(motivo ?? envioResultado.Error);

        // Sent Items no está en el recurso vigilado por la suscripción (solo
        // Inbox) — un mensaje Saliente propio nunca vuelve por webhook, así
        // que no necesita MensajeExternoId para idempotencia. El Id que da Graph
        // (solo la respuesta con marca) va a la traza de origen.
        return Result.Exito<(Mensaje, string?)>(
            (conversacion.AgregarMensaje(DireccionMensaje.Saliente, conversacion.Canal, conexion.BuzonEmail, cuerpoHtml), envioResultado.Valor));
    }
}
