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
    IOptions<ComunicacionesRemitenteOptions> opcionesRemitente,
    IUnitOfWork unitOfWork,
    ILogger<ResponderConversacionCommandHandler> logger,
    IRegistroExportacionService registroSalida,
    IDescarteCambiosPendientes descarteCambios,
    MemoriasDeAutorizacion memorias,
    IActorAuditoria actorAuditoria,
    ITenantActual tenantActual)
    : IRequestHandler<ResponderConversacionCommand, Result>
{
    /// <summary>Para almacenar todos los adjuntos de un mensaje ya enviado: un almacén que no responde no puede impedir registrarlo.</summary>
    private static readonly TimeSpan TopeDelAlmacen = TimeSpan.FromSeconds(15);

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

        if (conversacion.ConexionIntegracionId is { } conexionId)
        {
            var envioResultado = await EnviarPorGraphAsync(
                conversacion, conexionId, request.CuerpoHtml, request.Adjuntos, request.Recordatorio,
                contenidoIaRevisada: sugerencia?.Origen == OrigenRespuestaSugerida.Vega, cancellationToken);
            if (envioResultado.EsFallido)
                return Result.Fallo(envioResultado.Error);
            // Sent Items no está en el recurso vigilado por la suscripción (solo
            // Inbox) — un mensaje Saliente propio nunca vuelve por webhook, así
            // que no necesita MensajeExternoId para idempotencia. El Id que da Graph
            // (solo la respuesta con marca) va a la traza de origen.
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
            ExigirAdjuntable(adjunto);
        foreach (var adjunto in request.Adjuntos ?? [])
            Adjuntar(mensaje, adjunto, await AlmacenarAsync(adjunto, cancellationToken));

        await unitOfWork.SaveChangesAsync(cancellationToken);
        return Result.Exito();
    }

    private async Task<string> AlmacenarAsync(AdjuntoParaEnviarDto adjunto, CancellationToken cancellationToken)
    {
        using var flujo = new MemoryStream(adjunto.Contenido);
        return await almacenamiento.GuardarAsync(flujo, adjunto.NombreArchivo, cancellationToken);
    }

    private static void Adjuntar(Mensaje mensaje, AdjuntoParaEnviarDto adjunto, string archivoUrl) =>
        mensaje.AgregarAdjunto(adjunto.NombreArchivo, adjunto.TipoContenido, adjunto.Contenido.LongLength, archivoUrl);

    /// <summary>
    /// Lanza si el adjunto no se podría asociar a un mensaje, por sus metadatos o por la referencia que dio el almacén. Las
    /// reglas son las de <see cref="AdjuntoMensaje"/>; antes de almacenarlo no hay referencia que comprobar.
    /// </summary>
    private static void ExigirAdjuntable(AdjuntoParaEnviarDto adjunto, string archivoUrl = "sin-almacenar") =>
        _ = new AdjuntoMensaje(IdentificadorEntidad.Nuevo(), adjunto.NombreArchivo, adjunto.TipoContenido, adjunto.Contenido.LongLength, archivoUrl);

    /// <summary>
    /// Los archivos se almacenan una sola vez y cada intento de registro los vuelve a adjuntar. El que falla se traza por su
    /// posición, porque su nombre puede llevar datos personales, y no impide que consten el mensaje ni los demás.
    /// </summary>
    private async Task RegistrarAceptadoAsync(
        Conversacion conversacion, EnvioAceptado aceptado, string remitente, ResponderConversacionCommand request, RespuestaSugerida? sugerencia)
    {
        var registro = new RegistroEnvioAceptado(repositorio, comunicaciones, unitOfWork, descarteCambios, actorAuditoria, tenantActual, logger);
        var almacenados = await AlmacenarAdjuntosAsync(registro, aceptado, request);

        var resultado = await registro.RegistrarAsync(conversacion, aceptado, (destino, intento) =>
        {
            var mensaje = destino.AgregarMensaje(
                DireccionMensaje.Saliente, aceptado.Canal, remitente, request.CuerpoHtml, intento.AceptadoEnUtc, mensajeId: intento.MensajeId);
            OrigenContenidoEnvio.RegistrarEn(mensaje, sugerencia);
            foreach (var (adjunto, archivoUrl) in almacenados)
                Adjuntar(mensaje, adjunto, archivoUrl);
            return Task.CompletedTask;
        });

        if (almacenados.Count == 0 || resultado == ResultadoRegistro.Consta)
            return;
        if (resultado == ResultadoRegistro.NoConsta)
            await EliminarSinReferenciaAsync(registro, aceptado, request.ConversacionId, [.. almacenados.Select(a => a.ArchivoUrl)]);
        else
            logger.LogError(
                "No se sabe si el mensaje enviado por Graph consta en la conversación {ConversacionId}: se conservan sus {Archivos} archivos almacenados, que pueden no tener referencia. Requiere reconciliación manual.",
                request.ConversacionId, almacenados.Count);
    }

    private async Task<List<(AdjuntoParaEnviarDto Adjunto, string ArchivoUrl)>> AlmacenarAdjuntosAsync(
        RegistroEnvioAceptado registro, EnvioAceptado aceptado, ResponderConversacionCommand request)
    {
        var almacenados = new List<(AdjuntoParaEnviarDto, string)>();
        var recibidos = request.Adjuntos ?? [];
        using var tope = new CancellationTokenSource(TopeDelAlmacen);
        for (var i = 0; i < recibidos.Count; i++)
        {
            try
            {
                // El almacén guarda en el Tenant del circuito: con otra identidad podría no ser el de la conversación.
                if (!await registro.SigueLaIdentidadAsync(aceptado))
                {
                    logger.LogError(
                        "El mensaje se envió por Graph pero {Adjuntos} de sus adjuntos no se almacenaron para la conversación {ConversacionId}: el circuito ya no tiene la identidad que autorizó el envío. Requiere reconciliación manual.",
                        recibidos.Count - i, request.ConversacionId);
                    break;
                }

                ExigirAdjuntable(recibidos[i]);
                var archivoUrl = await AlmacenarAsync(recibidos[i], tope.Token);
                try
                {
                    ExigirAdjuntable(recibidos[i], archivoUrl);
                }
                catch (ArgumentException)
                {
                    // Sin referencia no hay con qué borrarlo.
                    if (!string.IsNullOrWhiteSpace(archivoUrl))
                        await EliminarSinReferenciaAsync(registro, aceptado, request.ConversacionId, [archivoUrl]);
                    throw;
                }

                almacenados.Add((recibidos[i], archivoUrl));
            }
#pragma warning disable CA1031 // El mensaje ya salió: que falle un adjunto no puede dejarlo sin registrar.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                logger.LogError(
                    "El mensaje se envió por Graph pero su adjunto número {Posicion} no se pudo guardar en la conversación {ConversacionId}. Requiere reconciliación manual. {Diagnostico}",
                    i + 1, request.ConversacionId, DiagnosticoExcepcion.Describir(ex));
            }
        }

        return almacenados;
    }

    /// <summary>
    /// Solo con la falta de referencia confirmada. El borrado no afecta al resultado del envío: lo que no se pueda borrar queda
    /// en la traza, con cuántos son y sin sus nombres (mismo criterio que la ingesta de correo con sus archivos huérfanos).
    /// El almacén busca el archivo en el Tenant del circuito y no avisa si no lo encuentra, así que un borrado solo cuenta como
    /// hecho si el circuito seguía con la identidad del envío antes y después.
    /// </summary>
    private async Task EliminarSinReferenciaAsync(
        RegistroEnvioAceptado registro, EnvioAceptado aceptado, Guid conversacionId, IReadOnlyList<string> archivos)
    {
        using var tope = new CancellationTokenSource(TopeDelAlmacen);
        var sinBorrar = 0;
        Exception? fallo = null;
        foreach (var archivoUrl in archivos)
        {
            try
            {
                if (await registro.SigueLaIdentidadAsync(aceptado))
                {
                    await almacenamiento.EliminarAsync(archivoUrl, tope.Token);
                    if (await registro.SigueLaIdentidadAsync(aceptado))
                        continue;
                }

                sinBorrar++;
            }
#pragma warning disable CA1031 // El mensaje ya salió: limpiar un archivo no puede devolver un error que invite a repetirlo.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                sinBorrar++;
                fallo = ex;
            }
        }

        if (sinBorrar > 0)
            logger.LogError(
                "No se pudo confirmar el borrado de {Archivos} archivos sin referencia de un mensaje enviado por Graph en la conversación {ConversacionId}. Requiere reconciliación manual. {Diagnostico}",
                sinBorrar, conversacionId, fallo is null ? null : DiagnosticoExcepcion.Describir(fallo));
    }

    /// <summary>Con el envío aceptado, la dirección del buzón por el que salió y el identificador de Graph, si lo da.</summary>
    private async Task<Result<(string Remitente, string? MensajeExternoId)>> EnviarPorGraphAsync(
        Conversacion conversacion, Guid conexionId, string cuerpoHtml, IReadOnlyList<AdjuntoParaEnviarDto>? adjuntos,
        PropuestaRecordatorioConversacion? recordatorio, bool contenidoIaRevisada, CancellationToken cancellationToken)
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

        // Solo aquí: el remitente simulado de las demos no saca nada del sistema. El destinatario
        // de un /reply es quien escribió el mensaje al que se responde.
        await registroSalida.RegistrarSalidaAsync(
            OrigenSalidaComunicacion.Respuesta, conexion.Id, [ultimoMensajeEntrante.Remitente], copia: null, adjuntos, cancellationToken);

        var accessTokenResultado = await accesoGraph.ObtenerAccessTokenVigenteYGuardarAsync(conexion, cancellationToken);
        if (accessTokenResultado.EsFallido)
            return Result.Fallo<(string, string?)>(accessTokenResultado.Error);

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
            return Result.Fallo<(string, string?)>(motivo!);

        // La respuesta con marca son varias llamadas a Graph: la misma puerta otra vez justo antes del envío.
        var envioResultado = await graphClient.EnviarRespuestaAsync(
            accessTokenResultado.Valor, BuzonGraph.De(conexion), ultimoMensajeEntrante.MensajeExternoId!, cuerpoHtml, adjuntos, cancellationToken,
            contenidoIaRevisada: contenidoIaRevisada,
            puertaAntesDeEnviar: PuedeSalirAsync);
        if (envioResultado.EsFallido)
            return Result.Fallo<(string, string?)>(motivo ?? envioResultado.Error);

        return Result.Exito<(string, string?)>((conexion.BuzonEmail, envioResultado.Valor));
    }
}
