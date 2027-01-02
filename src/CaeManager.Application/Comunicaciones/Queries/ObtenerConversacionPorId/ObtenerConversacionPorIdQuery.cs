using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Comunicaciones.Matching;
using CaeManager.Application.Documentos;
using CaeManager.Application.Empresas;
using CaeManager.Application.Reclamaciones;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.TiposDocumento;
using CaeManager.Application.Trabajadores;
using CaeManager.Application.Visitas;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Documentos;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Comunicaciones.Queries.ObtenerConversacionPorId;

[AreaDelEncargo("Comunicaciones")]
public record ObtenerConversacionPorIdQuery(Guid Id) : IRequest<ConversacionDetalleDto?>;

/// <summary>
/// <paramref name="CuerpoHtml"/> sale ya saneado por
/// <see cref="ISanitizadorHtmlService"/> — es la única forma en que el cuerpo
/// de un mensaje abandona la capa de aplicación, y por eso puede renderizarse
/// como <c>MarkupString</c>. Quien añada otra ruta de lectura del cuerpo tiene
/// que sanear igual (hallazgo N-1 de Project-Hydra-Negocio/seguridad/INFORME-AUDITORIA-2.md).
/// </summary>
/// <param name="RolPuedeDescargar">
/// Falso en el paquete documental que TALVEG adjunta al hilo si el rol efectivo no lo obtiene
/// (<see cref="PaqueteDocumentalEnHilo"/>): el hilo lo nombra sin enlace. La entrega la decide la descarga.
/// </param>
public record AdjuntoDetalleDto(Guid Id, string NombreArchivo, string TipoContenido, long TamanoBytes, bool RolPuedeDescargar = true);

/// <summary>Se expone mientras está pendiente y el Centro sugerido, si se ha identificado, es visible.</summary>
public record SugerenciaVisitaDetalleDto(
    Guid Id, Guid? CentroId, string? CentroNombre, DateOnly? FechaInicioSugerida, DateOnly? FechaFinSugerida, string Resumen,
    int Confianza, int ConfianzaCentro, int ConfianzaFechas);

/// <summary>
/// Un ítem (DetalleSugerenciaGestionCorreo) todavía sin resolver cuyo Trabajador, si se ha identificado, es visible.
/// <paramref name="Id"/> identifica el ítem. Un mensaje puede tener varios. <paramref name="Resumen"/> y
/// <paramref name="Confianza"/> son del mensaje completo y se repiten en cada ítem que le pertenece.
/// El resumen es genérico si algún Trabajador del grupo queda fuera del ámbito efectivo.
/// <paramref name="EsRepeticionSinConfirmar"/> marca el ítem que repite un pendiente ya reclamado y que nadie ha confirmado
/// como importante: en un mensaje mixto, o con el ítem nuevo fuera de la cartera, el agregado del mensaje no lo dice.
/// </summary>
public record SugerenciaGestionDetalleDto(
    Guid Id, Guid? TrabajadorId, string? TrabajadorNombre, Guid? TipoDocumentoId, string? TipoDocumentoNombre, string Resumen,
    int Confianza, int ConfianzaTrabajador, int ConfianzaTipoDocumento, bool EsRepeticionSinConfirmar = false);

/// <summary>
/// <paramref name="MotivoRuido"/>/<paramref name="RuidoConfirmadoManualmente"/> vienen de
/// <see cref="ClasificacionRuidoMensaje"/> (ronda de reducción de ruido en Comunicaciones).
/// <paramref name="TieneSoloRepeticionesPendientes"/> es distinto: true cuando el mensaje tiene
/// ítems de Gestión pendientes visibles (<see cref="SugerenciasGestion"/> no vacío) y TODOS los ítems pendientes,
/// incluidos los restringidos, están marcados
/// como repetición de un pendiente ya reclamado (<c>ClasificacionRuidoDetalleGestion</c>) — un
/// mensaje con un ítem repetido y uno genuinamente nuevo no cuenta como ruido, solo cuando no queda
/// nada nuevo que atender.
/// </summary>
/// <param name="EsAutomatico">Un acuse o una autorrespuesta (<see cref="Mensaje.EsAutomatico"/>): no dice en qué punto está el hilo.</param>
public record MensajeDetalleDto(
    Guid Id, DireccionMensaje Direccion, CanalConversacion Canal, string Remitente, string CuerpoHtml, DateTime FechaUtc,
    IReadOnlyList<AdjuntoDetalleDto> Adjuntos, SugerenciaVisitaDetalleDto? SugerenciaVisita,
    IReadOnlyList<SugerenciaGestionDetalleDto> SugerenciasGestion, EstadoEntregaMensaje? EstadoEntrega = null, string? ErrorEntrega = null,
    MotivoRuidoMensaje MotivoRuido = MotivoRuidoMensaje.Ninguno, bool RuidoConfirmadoManualmente = false,
    bool TieneSoloRepeticionesPendientes = false, bool EsAutomatico = false)
{
    /// <summary>
    /// Regla efectiva de ruido de Comunicaciones: clasificado como ruido o con solo repeticiones pendientes, y sin que
    /// nadie haya confirmado que sí importa. La usan el hilo y «Qué hay que hacer».
    /// </summary>
    public bool EsRuidoSinConfirmar =>
        (MotivoRuido != MotivoRuidoMensaje.Ninguno || TieneSoloRepeticionesPendientes) && !RuidoConfirmadoManualmente;
}

/// <summary>El correo y el rol proceden del hilo. La referencia a Centro o Trabajador exige alcance de lectura,
/// y la referencia a Empresa o Subcontrata exige alcance de gestión.</summary>
public record ParticipanteDetalleDto(
    Guid Id, string Email, RolParticipante Rol, TipoParticipanteOrigen TipoOrigen, Guid? EntidadRelacionadaId);

/// <summary>
/// Entrada "Sistema/Evento" del Unified Timeline (Project-Hydra-Negocio/tecnico/docs/COMUNICACIONES.md
/// § 12.3/§ 16.7). <paramref name="Descripcion"/> se calcula aquí, en el
/// momento de leer — EventoConversacion no la guarda para no quedar
/// desfasada si la entidad referenciada cambia después. Un Documento no legible o una Visita de un Centro no visible
/// deja un hecho genérico sin referencia.
/// </summary>
public record EventoDetalleDto(Guid Id, TipoEventoConversacion Tipo, Guid? ReferenciaId, DateTime FechaUtc, string Descripcion);

/// <summary>
/// Propuesta del Conversation Matching Engine (§ 13.2) — solo se calcula
/// para conversaciones WhatsApp vivas con Cliente empresarial resuelto y solo
/// propone destinos visibles según la regla del detalle. Se recalcula en cada
/// lectura y se confirma con VincularConversacionCommand.
/// </summary>
public record SugerenciaVinculacionDetalleDto(Guid ConversacionDestinoId, string AsuntoDestino, DesgloseCoincidenciaDto Desglose);

/// <summary>
/// <see cref="AdjuntoMensaje.DocumentoId"/> solo existe para los adjuntos repartidos —
/// "Documentos citados" del panel de contexto se arma en tres niveles de
/// certeza decreciente, todos calculados en cada lectura (ver
/// ObtenerDocumentosCitadosAsync):
/// <see cref="Confirmado"/> viene de EventoConversacion (DocumentoActualizado
/// y, vía ReclamacionesDocumentalesDocumento, ReclamacionEnviada) y exige la misma legibilidad del Documento que su ficha.
/// <see cref="CandidatoIA"/> viene de DetalleSugerenciaGestionCorreo pendiente
/// — la IA detectó un TipoDocumento/Trabajador candidato en un mensaje, pero
/// no hay Documento concreto todavía.
/// <see cref="DelPropietario"/> es el fallback cuando no hay señal directa:
/// Documentos operativos legibles del Trabajador o la Empresa que participan en el hilo.
/// </summary>
public enum NivelConfianzaDocumentoCitado { Confirmado, CandidatoIA, DelPropietario }

public record DocumentoCitadoDetalleDto(
    Guid? DocumentoId, string TipoDocumentoNombre, string? PropietarioNombre, DateOnly? FechaVencimiento,
    NivelConfianzaDocumentoCitado Nivel);

/// <summary>Una Visita creada desde el hilo, sin cancelar y de un Centro visible para quien consulta.</summary>
public record VisitaDelHiloDto(Guid Id, string CentroNombre, DateOnly FechaInicio, DateOnly FechaFin, Guid CentroId);

/// <param name="Version">La de la conversación, leída antes que <paramref name="Mensajes"/>: si entra uno entre las dos lecturas, sale en la
/// lista con la versión anterior, y quien decida con ella recibe un conflicto en vez de decidir sobre un mensaje que pudo no ver.</param>
/// <param name="EstadoDesdeUtc">Desde cuándo está el hilo en <paramref name="Estado"/>: con él se dice desde cuándo se espera.</param>
/// <param name="Visitas">Por fecha de entrada. Vacía para el Tenant solo Inbound (D6=a), al que no se le proyectan Visitas.</param>
/// <param name="DestinatarioRespuesta">
/// A quién se responde por correo: quien escribió el último entrante de <see cref="RecordatoriosPropuestosPendientes.AQuienResponderia"/>, el
/// mismo del envío mientras la conversación siga en <paramref name="Version"/>. Nulo sin buzón conectado o sin ninguno.
/// </param>
public record ConversacionDetalleDto(
    Guid Id,
    Guid? ClienteId,
    string? ClienteRazonSocial,
    string Asunto,
    EstadoConversacion Estado,
    Guid? EjecutivoAsignadoId,
    string? Etiquetas,
    DateTime FechaUltimoMensajeUtc,
    IReadOnlyList<MensajeDetalleDto> Mensajes,
    IReadOnlyList<ParticipanteDetalleDto> Participantes,
    IReadOnlyList<EventoDetalleDto> Eventos,
    IReadOnlyList<DocumentoCitadoDetalleDto> DocumentosCitados,
    Guid Version,
    CanalConversacion Canal = CanalConversacion.Correo,
    string? TelefonoContacto = null,
    DateTime? FechaUltimoMensajeEntranteUtc = null,
    SugerenciaVinculacionDetalleDto? SugerenciaVinculacion = null,
    bool EsConversacionInformativaPreCae = false,
    string? ResumenRelevanciaCae = null,
    PrioridadConversacion Prioridad = PrioridadConversacion.Normal,
    long NumeroTicket = 0,
    Guid? ConexionEntradaId = null,
    DateTime? EstadoDesdeUtc = null,
    IReadOnlyList<VisitaDelHiloDto>? Visitas = null,
    string? DestinatarioRespuesta = null);

/// <summary>
/// El acceso se decide con las anclas que la conversación tiene en la base, y todo lo que se devuelve (mensajes, adjuntos,
/// sugerencias, eventos y visitas) se lee en esa misma instantánea (<see cref="LecturaConVisibilidad"/>): si otra persona la
/// asigna a un Cliente empresarial fuera de la Asignación de Cartera de quien lee, lo que entre después no sale aquí. Sin
/// acceso, o con una Sesión Privilegiada seleccionada que ya no resuelve, devuelve <c>null</c>.
/// </summary>
public class ObtenerConversacionPorIdQueryHandler(
    ICentrosQueryContext centrosContext, IComunicacionesQueryContext comunicacionesContext,
    ITrabajadoresQueryContext trabajadoresContext, ITiposDocumentoQueryContext tiposDocumentoContext,
    IVisitasQueryContext visitasContext, ILectorDocumentosLegibles lectorDocumentos, IEmpresasQueryContext empresasContext,
    IReclamacionesQueryContext reclamacionesContext,
    IAlcanceDatosService alcanceDatos, ISanitizadorHtmlService sanitizadorHtml,
    IMotorCoincidenciaConversacionesService motorCoincidencia,
    IPoliticaNotaInterna politicaNotaInterna, LecturaConVisibilidad lecturaConVisibilidad,
    ICurrentUserService? currentUserService = null)
    : IRequestHandler<ObtenerConversacionPorIdQuery, ConversacionDetalleDto?>
{
    public Task<ConversacionDetalleDto?> Handle(ObtenerConversacionPorIdQuery request, CancellationToken cancellationToken) =>
        lecturaConVisibilidad.EjecutarAsync(dentro => LeerAsync(request, dentro), sinAcceso: null, cancellationToken);

    private async Task<ConversacionDetalleDto?> LeerAsync(ObtenerConversacionPorIdQuery request, CancellationToken cancellationToken)
    {
        // Conversacion.ClienteId es un Empresa.Id desde F3b (AsignarClienteConversacionCommand
        // resuelve el Cliente vía IEmpresaRepository): "Cliente" es una Empresa contraparte.
        var conversacion = await (
            from c in comunicacionesContext.Conversaciones
            join cliente in empresasContext.Empresas on c.ClienteId equals cliente.Id into clientesUnidos
            from cliente in clientesUnidos.DefaultIfEmpty()
            where c.Id == request.Id
            select new
            {
                c.Id,
                c.ClienteId,
                c.EmpresaId,
                ClienteRazonSocial = cliente != null ? cliente.RazonSocial : null,
                c.Asunto,
                c.Estado,
                c.Prioridad,
                c.NumeroTicket,
                c.EjecutivoAsignadoId,
                c.Etiquetas,
                c.FechaUltimoMensajeUtc,
                c.Canal,
                c.TelefonoContacto,
                c.FechaUltimoMensajeEntranteUtc,
                c.ConexionIntegracionId,
                c.EstadoDesdeUtc,
                c.Version
            })
            .FirstOrDefaultAsync(cancellationToken);

        if (conversacion is null) return null;

        // La misma regla que la lista (ObtenerConversacionesQueryHandler), con
        // la misma expresión (VisibilidadConversacion): acotar solo el listado
        // dejaba el hilo accesible a quien tuviera el Guid. Cubre el buzón
        // personal de OTRO Gestor CAE (nunca se abre desde aquí, tenga o no
        // Cliente resuelto), el ancla Cliente por cartera, el ancla Empresa
        // contraparte por alcance de gestión (vacío para el rol Cliente) y la
        // cola de triaje solo con IAlcanceDatosService.TriajeVisibleAsync. Es
        // también la regla del endpoint de adjuntos.
        if (!await alcanceDatos.ConversacionVisibleAsync(
                conversacion.ClienteId, conversacion.EmpresaId, conversacion.ConexionIntegracionId, cancellationToken))
        {
            return null;
        }

        var cartera = new CarteraEnMemoria(alcanceDatos);
        // Se materializa antes de proyectar al DTO porque el saneado corre en
        // memoria: no hay forma de traducir el sanitizador a SQL.
        // El Id desempata dos mensajes de la misma fecha, como en el resto de Comunicaciones: el último de esta lista es el
        // último del hilo (lo usa «Qué hay que hacer»).
        var mensajesCrudos = await comunicacionesContext.Mensajes
            .Where(m => m.ConversacionId == request.Id)
            .OrderBy(m => m.FechaUtc)
            .ThenBy(m => m.Id)
            .Select(m => new { m.Id, m.Direccion, m.Canal, m.Remitente, m.CuerpoHtml, m.FechaUtc, m.EstadoEntrega, m.ErrorEntrega, m.EsAutomatico, m.MensajeExternoId })
            .ToListAsync(cancellationToken);

        // Ninguna lectura por identificadores sale con la lista vacía: no traería filas y es una sentencia de más
        // (presupuesto de EscalaPresupuestoSqlYAislamientoTests).
        var mensajeIds = mensajesCrudos.Select(m => m.Id).ToList();
        var adjuntos = mensajeIds.Count == 0 ? [] : await comunicacionesContext.AdjuntosMensaje
            .Where(a => mensajeIds.Contains(a.MensajeId))
            .OrderBy(a => a.NombreArchivo).ThenBy(a => a.Id)
            .Select(a => new { a.MensajeId, a.Id, a.NombreArchivo, a.TipoContenido, a.TamanoBytes })
            .ToListAsync(cancellationToken);
        // El rol solo se resuelve si el hilo lleva el paquete; sin servicio de usuario, como sin rol, no hay enlace.
        var mensajesConPaquete = mensajesCrudos
            .Where(m => PaqueteDocumentalEnHilo.LoLleva(m.Direccion, m.Remitente)).Select(m => m.Id).ToHashSet();
        var obtienePaquete = currentUserService is not null && adjuntos.Any(a => mensajesConPaquete.Contains(a.MensajeId))
            && PaqueteDocumentalEnHilo.LoObtiene(await currentUserService.ObtenerRolEfectivoAsync());
        var adjuntosPorMensaje = adjuntos
            .GroupBy(a => a.MensajeId)
            .ToDictionary(g => g.Key, g => g.Select(a => new AdjuntoDetalleDto(
                a.Id, a.NombreArchivo, a.TipoContenido, a.TamanoBytes,
                RolPuedeDescargar: obtienePaquete || !mensajesConPaquete.Contains(a.MensajeId))).ToList());

        // D6=a: al Tenant solo Inbound (AmbitoComunicacionesSoloInbound) no se le proyectan las sugerencias de Visita ni las
        // de Gestión pendientes: son de Outbound, y llevan el Centro, sus fechas, el Trabajador y el tipo de documento.
        // Coherente con PeticionDeOutbound, que le cierra ObtenerSugerenciaVisitaCorreo y sus pendientes.
        var sinSugerencias = AmbitoComunicacionesSoloInbound.Activo;

        // Sin rastreo: el contexto del circuito devolvería la sugerencia con el Centro que tenía al cargarla.
        var sugerenciasPendientes = sinSugerencias || mensajeIds.Count == 0 ? [] : await comunicacionesContext.SugerenciasVisitaCorreo
            .AsNoTracking()
            .Where(s => mensajeIds.Contains(s.MensajeId) && !s.Resuelta)
            .ToListAsync(cancellationToken);

        var sugerenciasVisitaVisibles = new List<SugerenciaVisitaCorreo>();
        foreach (var sugerencia in sugerenciasPendientes)
        {
            if (await SugerenciasDeConversacionVisibles.VisitaVisibleAsync(sugerencia.CentroId, cartera, cancellationToken))
                sugerenciasVisitaVisibles.Add(sugerencia);
        }

        var centroIdsSugeridos = sugerenciasVisitaVisibles.Where(s => s.CentroId is not null).Select(s => s.CentroId!.Value).Distinct().ToList();
        var nombresCentro = new Dictionary<Guid, string>();
        await CompletarNombresAsync(nombresCentro, centroIdsSugeridos, faltan => centrosContext.Centros
            .Where(x => faltan.Contains(x.Id))
            .Select(x => new { x.Id, x.Nombre })
            .ToDictionaryAsync(x => x.Id, x => x.Nombre, cancellationToken));

        var sugerenciasPorMensaje = sugerenciasVisitaVisibles.ToDictionary(
            s => s.MensajeId,
            s => new SugerenciaVisitaDetalleDto(
                s.Id, s.CentroId, s.CentroId is not null ? nombresCentro.GetValueOrDefault(s.CentroId.Value) : null,
                s.FechaInicioSugerida, s.FechaFinSugerida, s.Resumen, s.Confianza, s.ConfianzaCentro, s.ConfianzaFechas));

        var sugerenciasGestionPendientes = sinSugerencias || mensajeIds.Count == 0 ? [] : await comunicacionesContext.SugerenciasGestionCorreo
            .Where(s => mensajeIds.Contains(s.MensajeId))
            .Select(s => new { s.Id, s.MensajeId, s.Resumen, s.Confianza })
            .ToListAsync(cancellationToken);

        var sugerenciaGestionIds = sugerenciasGestionPendientes.Select(s => s.Id).ToList();
        // Sin seguimiento: si el circuito ya tiene el ítem rastreado, EF devolvería su Resuelta anterior y no la de la base.
        var detalles = sugerenciaGestionIds.Count == 0 ? [] : await comunicacionesContext.DetallesSugerenciaGestionCorreo
            .AsNoTracking()
            .Where(d => sugerenciaGestionIds.Contains(d.SugerenciaGestionCorreoId))
            .ToListAsync(cancellationToken);

        var sugerenciasConResumenRestringido = new HashSet<Guid>();
        var detallesVisiblesPendientes = new List<DetalleSugerenciaGestionCorreo>();
        foreach (var detalle in detalles)
        {
            // El resumen es común a todo el mensaje y puede mencionar Trabajadores de ítems ya resueltos.
            if (!await SugerenciasDeConversacionVisibles.GestionVisibleAsync(detalle.TrabajadorId, cartera, cancellationToken))
                sugerenciasConResumenRestringido.Add(detalle.SugerenciaGestionCorreoId);
            else if (!detalle.Resuelta)
                detallesVisiblesPendientes.Add(detalle);
        }

        var trabajadorIdsSugeridos = detallesVisiblesPendientes.Where(d => d.TrabajadorId is not null).Select(d => d.TrabajadorId!.Value).Distinct().ToList();
        var nombresTrabajador = new Dictionary<Guid, string>();
        await CompletarNombresAsync(nombresTrabajador, trabajadorIdsSugeridos, faltan => trabajadoresContext.Trabajadores
            .Where(x => faltan.Contains(x.Id))
            .Select(x => new { x.Id, Nombre = x.Nombre + " " + x.Apellidos })
            .ToDictionaryAsync(x => x.Id, x => x.Nombre, cancellationToken));

        var tipoDocumentoIdsSugeridos = detallesVisiblesPendientes.Where(d => d.TipoDocumentoId is not null).Select(d => d.TipoDocumentoId!.Value).Distinct().ToList();
        var nombresTipoDocumento = new Dictionary<Guid, string>();
        await CompletarNombresAsync(nombresTipoDocumento, tipoDocumentoIdsSugeridos, faltan => tiposDocumentoContext.TiposDocumento
            .Where(x => faltan.Contains(x.Id))
            .Select(x => new { x.Id, x.Nombre })
            .ToDictionaryAsync(x => x.Id, x => x.Nombre, cancellationToken));

        var detallesPendientes = detalles.Where(d => !d.Resuelta).ToList();
        var detalleIdsPendientes = detallesPendientes.Select(d => d.Id).ToList();
        var repeticiones = detalleIdsPendientes.Count == 0 ? [] : await comunicacionesContext.ClasificacionesRuidoDetalleGestion
            .Where(c => detalleIdsPendientes.Contains(c.DetalleSugerenciaGestionCorreoId) && !c.ConfirmadaManualmente)
            .Select(c => c.DetalleSugerenciaGestionCorreoId)
            .ToListAsync(cancellationToken);
        var detalleIdsRepeticion = repeticiones.ToHashSet();

        var sugerenciasGestionPorMensaje = sugerenciasGestionPendientes
            .Join(detallesVisiblesPendientes, s => s.Id, d => d.SugerenciaGestionCorreoId, (s, d) => new { Sugerencia = s, Detalle = d })
            .GroupBy(x => x.Sugerencia.MensajeId)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<SugerenciaGestionDetalleDto>)g
                    .Select(x => new SugerenciaGestionDetalleDto(
                        x.Detalle.Id,
                        x.Detalle.TrabajadorId, x.Detalle.TrabajadorId is not null ? nombresTrabajador.GetValueOrDefault(x.Detalle.TrabajadorId.Value) : null,
                        x.Detalle.TipoDocumentoId, x.Detalle.TipoDocumentoId is not null ? nombresTipoDocumento.GetValueOrDefault(x.Detalle.TipoDocumentoId.Value) : null,
                        sugerenciasConResumenRestringido.Contains(x.Sugerencia.Id) ? "Sugerencia de gestión pendiente." : x.Sugerencia.Resumen,
                        x.Sugerencia.Confianza, x.Detalle.ConfianzaTrabajador, x.Detalle.ConfianzaTipoDocumento,
                        detalleIdsRepeticion.Contains(x.Detalle.Id)))
                    .ToList());

        var clasificacionesMensaje = mensajeIds.Count == 0 ? [] : await comunicacionesContext.ClasificacionesRuidoMensaje
            .Where(c => mensajeIds.Contains(c.MensajeId))
            .Select(c => new { c.MensajeId, c.Motivo, c.ConfirmadaManualmente })
            .ToDictionaryAsync(c => c.MensajeId, cancellationToken);

        var soloRepeticionesPorMensaje = sugerenciasGestionPendientes
            .Join(detallesPendientes, s => s.Id, d => d.SugerenciaGestionCorreoId, (s, d) => new { s.MensajeId, DetalleId = d.Id })
            .GroupBy(x => x.MensajeId)
            .ToDictionary(g => g.Key, g => SugerenciasDeConversacionVisibles.TieneSoloRepeticionesPendientes(
                g.Select(x => detalleIdsRepeticion.Contains(x.DetalleId)), sugerenciasGestionPorMensaje.ContainsKey(g.Key)));

        var mensajes = mensajesCrudos
            .Select(m =>
            {
                var clasificacion = clasificacionesMensaje.GetValueOrDefault(m.Id);
                return new MensajeDetalleDto(
                    m.Id, m.Direccion, m.Canal, m.Remitente, sanitizadorHtml.Sanear(m.CuerpoHtml), m.FechaUtc,
                    adjuntosPorMensaje.GetValueOrDefault(m.Id, []), sugerenciasPorMensaje.GetValueOrDefault(m.Id),
                    sugerenciasGestionPorMensaje.GetValueOrDefault(m.Id, []), m.EstadoEntrega, m.ErrorEntrega,
                    clasificacion?.Motivo ?? MotivoRuidoMensaje.Ninguno,
                    clasificacion?.ConfirmadaManualmente ?? false,
                    soloRepeticionesPorMensaje.GetValueOrDefault(m.Id), m.EsAutomatico);
            })
            .ToList();

        var clasificacionRelevancia = await comunicacionesContext.ClasificacionesRelevanciaCae
            .Where(c => c.ConversacionId == request.Id)
            .Select(c => new { c.EsAccionableCae, c.Resumen })
            .FirstOrDefaultAsync(cancellationToken);
        var esConversacionInformativaPreCae = clasificacionRelevancia is { EsAccionableCae: false };

        var participantes = await comunicacionesContext.ParticipantesConversacion
            .Where(p => p.ConversacionId == request.Id)
            .Select(p => new ParticipanteDetalleDto(p.Id, p.Email, p.Rol, p.TipoOrigen, p.EntidadRelacionadaId))
            .ToListAsync(cancellationToken);
        // Los Documentos citados usan su propio alcance de lectura, también cuando el participante queda fuera del de gestión.
        var empresaIdsDeParticipantes = participantes
            .Where(p => p.TipoOrigen == TipoParticipanteOrigen.Empresa && p.EntidadRelacionadaId is not null)
            .Select(p => p.EntidadRelacionadaId!.Value).Distinct().ToList();
        for (var i = 0; i < participantes.Count; i++)
        {
            var participante = participantes[i];
            if (participante.EntidadRelacionadaId is not { } entidadId) continue;

            var referenciaVisible = participante.TipoOrigen switch
            {
                TipoParticipanteOrigen.Trabajador => await cartera.TrabajadorVisibleAsync(entidadId, cancellationToken),
                TipoParticipanteOrigen.Centro => await cartera.CentroVisibleAsync(entidadId, cancellationToken),
                TipoParticipanteOrigen.Empresa => await cartera.EmpresaParaGestionVisibleAsync(entidadId, cancellationToken),
                TipoParticipanteOrigen.Subcontrata => await cartera.SubcontrataParaGestionVisibleAsync(entidadId, cancellationToken),
                _ => true
            };
            if (!referenciaVisible)
                participantes[i] = participante with { EntidadRelacionadaId = null };
        }

        var eventosCrudos = await ObtenerEventosCrudosAsync(request.Id, cancellationToken);
        var reclamacionIds = eventosCrudos.Where(e => e.Tipo == TipoEventoConversacion.ReclamacionEnviada).Select(e => e.ReferenciaId).ToList();
        var lineasReclamadas = reclamacionIds.Count == 0
            ? []
            : await reclamacionesContext.ReclamacionesDocumentalesDocumento
                .Where(d => reclamacionIds.Contains(d.ReclamacionDocumentalId))
                .Select(d => new LineaReclamada(d.ReclamacionDocumentalId, d.DocumentoId, d.TrabajadorId))
                .ToListAsync(cancellationToken);

        // El nombre del Cliente empresarial ya vino con la conversación.
        var nombresEmpresa = new Dictionary<Guid, string>();
        var empresaEnPosicionCliente = conversacion.ClienteId;
        if (empresaEnPosicionCliente is { } idDeEsaEmpresa && conversacion.ClienteRazonSocial is { } razonSocial) nombresEmpresa.Add(idDeEsaEmpresa, razonSocial);
        var (documentosCitados, actualizacionesPorDocumento) = await ObtenerDocumentosCitadosAsync(
            eventosCrudos, lineasReclamadas, participantes, empresaIdsDeParticipantes,
            mensajes.SelectMany(m => m.SugerenciasGestion).ToList(), nombresTipoDocumento, nombresTrabajador, nombresEmpresa, cancellationToken);
        var (eventos, visitasDelHilo) = await ObtenerEventosAsync(eventosCrudos, lineasReclamadas, actualizacionesPorDocumento, nombresCentro, cartera, cancellationToken);
        var sugerenciaVinculacion = await ObtenerSugerenciaVinculacionAsync(
            conversacion.Id, empresaEnPosicionCliente, conversacion.Canal, conversacion.Estado, conversacion.FechaUltimoMensajeUtc, cancellationToken);

        return new ConversacionDetalleDto(
            conversacion.Id, conversacion.ClienteId, conversacion.ClienteRazonSocial, conversacion.Asunto,
            conversacion.Estado, conversacion.EjecutivoAsignadoId, conversacion.Etiquetas, conversacion.FechaUltimoMensajeUtc,
            mensajes, participantes, eventos, documentosCitados, conversacion.Version, conversacion.Canal, conversacion.TelefonoContacto,
            conversacion.FechaUltimoMensajeEntranteUtc, sugerenciaVinculacion, esConversacionInformativaPreCae,
            esConversacionInformativaPreCae ? clasificacionRelevancia!.Resumen : null, conversacion.Prioridad,
            conversacion.NumeroTicket,
            conversacion.ConexionIntegracionId, conversacion.EstadoDesdeUtc, visitasDelHilo,
            conversacion.ConexionIntegracionId is null
                ? null
                // Ya vienen en el orden del envío (fecha e Id): el último es al que se responde.
                : mensajesCrudos.LastOrDefault(m => m.Direccion == DireccionMensaje.Entrante && m.Canal == CanalConversacion.Correo
                                                    && m.MensajeExternoId != null)?.Remitente);
    }

    private const int MaximoDocumentosDelPropietario = 5;

    /// <summary>
    /// Lee solo los nombres que esta misma lectura no tiene ya: ni con la lista vacía ni dos veces el mismo. Los diccionarios nacen y
    /// mueren en la instantánea, y un nombre solo sale por un identificador que ya pasó su comprobación de alcance.
    /// </summary>
    private static async Task CompletarNombresAsync(
        Dictionary<Guid, string> nombres, IEnumerable<Guid> ids, Func<List<Guid>, Task<Dictionary<Guid, string>>> leer)
    {
        var faltan = ids.Where(id => !nombres.ContainsKey(id)).ToList();
        if (faltan.Count == 0) return;

        foreach (var (id, nombre) in await leer(faltan)) nombres[id] = nombre;
    }

    /// <summary>Las citas confirmadas y las descripciones del historial comparten el mismo lote de Documentos legibles.</summary>
    private async Task<(IReadOnlyList<DocumentoCitadoDetalleDto> Citados, Dictionary<Guid, string> ActualizacionesPorDocumento)> ObtenerDocumentosCitadosAsync(
        IReadOnlyList<EventoCrudo> eventos, IReadOnlyList<LineaReclamada> lineasReclamadas, IReadOnlyList<ParticipanteDetalleDto> participantes,
        IReadOnlyList<Guid> empresaIdsDeParticipantes, IReadOnlyList<SugerenciaGestionDetalleDto> sugerenciasGestion,
        Dictionary<Guid, string> nombresTipoDocumento, Dictionary<Guid, string> nombresTrabajador, Dictionary<Guid, string> nombresEmpresa,
        CancellationToken cancellationToken)
    {
        // Una línea que pidió un Documento que faltaba carece de un Id que citar.
        var documentoIdsConfirmados = eventos
            .Where(e => e.Tipo == TipoEventoConversacion.DocumentoActualizado)
            .Select(e => e.ReferenciaId)
            .Concat(lineasReclamadas.Where(d => d.DocumentoId is not null).Select(d => d.DocumentoId!.Value))
            .Distinct()
            .ToList();

        var trabajadorIds = participantes
            .Where(p => p.TipoOrigen == TipoParticipanteOrigen.Trabajador && p.EntidadRelacionadaId is not null)
            .Select(p => p.EntidadRelacionadaId!.Value).Distinct().ToList();
        var legibles = await lectorDocumentos.CargarAsync(documentoIdsConfirmados, trabajadorIds, empresaIdsDeParticipantes, cancellationToken);
        var legiblesPorId = legibles.ToDictionary(d => d.Id);
        var confirmados = documentoIdsConfirmados.Where(legiblesPorId.ContainsKey).Select(id => legiblesPorId[id]).ToList();
        var idsConfirmados = documentoIdsConfirmados.ToHashSet();
        // El límite solo se aplica a los Documentos legibles de los titulares. Primero lo fechado, por vencimiento,
        // luego lo que está sin confirmar y al final lo que no caduca.
        var delPropietario = legibles.Where(d => !idsConfirmados.Contains(d.Id))
            .OrderBy(d => d.EstadoVigencia == EstadoVigenciaDocumento.VenceEnFecha ? 0
                : d.EstadoVigencia == EstadoVigenciaDocumento.SinConfirmar ? 1 : 2)
            .ThenBy(d => d.FechaVencimiento)
            .ThenBy(d => d.Id)
            .Take(MaximoDocumentosDelPropietario)
            .ToList();
        var documentos = confirmados.Concat(delPropietario).ToList();

        var tipoDocumentoIds = documentos.Select(d => d.TipoDocumentoId).Distinct().ToList();
        await CompletarNombresAsync(nombresTipoDocumento, tipoDocumentoIds, faltan => tiposDocumentoContext.TiposDocumento
            .Where(x => faltan.Contains(x.Id))
            .Select(x => new { x.Id, x.Nombre })
            .ToDictionaryAsync(x => x.Id, x => x.Nombre, cancellationToken));

        var trabajadorIdsDocumentos = documentos.Where(d => d.TrabajadorId is not null).Select(d => d.TrabajadorId!.Value).Distinct().ToList();
        await CompletarNombresAsync(nombresTrabajador, trabajadorIdsDocumentos, faltan => trabajadoresContext.Trabajadores
            .Where(x => faltan.Contains(x.Id))
            .Select(x => new { x.Id, Nombre = x.Nombre + " " + x.Apellidos })
            .ToDictionaryAsync(x => x.Id, x => x.Nombre, cancellationToken));

        var empresaIdsDocumentos = documentos.Where(d => d.EmpresaId is not null).Select(d => d.EmpresaId!.Value).Distinct().ToList();
        await CompletarNombresAsync(nombresEmpresa, empresaIdsDocumentos, faltan => empresasContext.Empresas
            .Where(x => faltan.Contains(x.Id))
            .Select(x => new { x.Id, Nombre = x.RazonSocial })
            .ToDictionaryAsync(x => x.Id, x => x.Nombre, cancellationToken));

        string? NombrePropietario(ResumenDocumentoLegible documento) =>
            documento.TrabajadorId is { } t ? nombresTrabajador.GetValueOrDefault(t)
                : documento.EmpresaId is { } e ? nombresEmpresa.GetValueOrDefault(e)
                : null;

        DocumentoCitadoDetalleDto ComoCita(ResumenDocumentoLegible documento, NivelConfianzaDocumentoCitado nivel) =>
            new(documento.Id, nombresTipoDocumento.GetValueOrDefault(documento.TipoDocumentoId, "Documento") + documento.Destino,
                NombrePropietario(documento), documento.FechaVencimiento, nivel);

        var resultado = confirmados.Select(d => ComoCita(d, NivelConfianzaDocumentoCitado.Confirmado)).ToList();

        // Deduplicado por TipoDocumento+Trabajador: el mismo candidato puede repetirse en varios
        // mensajes de la conversación (SugerenciasGestionPendientes ya viene aplanado por mensaje).
        foreach (var candidato in sugerenciasGestion
            .Where(s => s.TipoDocumentoId is not null)
            .DistinctBy(s => (s.TipoDocumentoId, s.TrabajadorId)))
        {
            resultado.Add(new DocumentoCitadoDetalleDto(
                null, candidato.TipoDocumentoNombre ?? "Documento", candidato.TrabajadorNombre, null,
                NivelConfianzaDocumentoCitado.CandidatoIA));
        }

        resultado.AddRange(delPropietario.Select(d => ComoCita(d, NivelConfianzaDocumentoCitado.DelPropietario)));

        var actualizaciones = confirmados.ToDictionary(d => d.Id, d =>
            $"Se ha actualizado el documento {nombresTipoDocumento.GetValueOrDefault(d.TipoDocumentoId, "sin tipo")}{d.Destino} de "
            + (NombrePropietario(d) ?? (d.TrabajadorId is null ? "una empresa" : "un trabajador")) + ".");
        return (resultado, actualizaciones);
    }

    /// <summary>
    /// Propone vincular un hilo WhatsApp vivo con otro hilo visible del mismo
    /// Cliente empresarial (§ 13.2). Sin Cliente empresarial resuelto no hay propuesta.
    /// </summary>
    private async Task<SugerenciaVinculacionDetalleDto?> ObtenerSugerenciaVinculacionAsync(
        Guid conversacionId, Guid? clienteId, CanalConversacion canal, EstadoConversacion estado,
        DateTime fechaUltimoMensajeUtc, CancellationToken cancellationToken)
    {
        if (canal != CanalConversacion.WhatsApp || clienteId is null) return null;
        if (!TransicionesEstadoConversacion.EsVivo(estado)) return null;

        var candidato = await motorCoincidencia.ProponerVinculacionAsync(
            conversacionId, clienteId.Value, fechaUltimoMensajeUtc, alcanceDatos, cancellationToken);
        return candidato is null ? null : new SugerenciaVinculacionDetalleDto(candidato.ConversacionId, candidato.Asunto, candidato.Desglose);
    }

    private async Task<List<EventoCrudo>> ObtenerEventosCrudosAsync(Guid conversacionId, CancellationToken cancellationToken)
    {
        var eventosCrudos = await comunicacionesContext.EventosConversacion
            .Where(e => e.ConversacionId == conversacionId)
            .Select(e => new EventoCrudo(e.Id, e.Tipo, e.ReferenciaId, e.FechaUtc))
            .ToListAsync(cancellationToken);

        // Cómo se reparte lo recibido es triaje interno, igual que ObtenerRepartoAdjuntosQuery.
        if (!await politicaNotaInterna.PuedeLeerAsync(cancellationToken))
            eventosCrudos.RemoveAll(e => e.Tipo is TipoEventoConversacion.AdjuntoRechazado or TipoEventoConversacion.AdjuntoDescartado
                or TipoEventoConversacion.AdjuntoReabierto or TipoEventoConversacion.AdjuntoDividido);

        // Hay un aviso por cada archivo que falta de un correo: se enseña uno por correo.
        return [.. eventosCrudos.DistinctBy(e => e.Tipo == TipoEventoConversacion.AdjuntosSinGuardar ? e.ReferenciaId : e.Id)];
    }

    /// <summary>El historial y las Visitas del hilo salen de la misma lectura de Visitas, ya acotada a los Centros visibles.</summary>
    private async Task<(IReadOnlyList<EventoDetalleDto> Eventos, IReadOnlyList<VisitaDelHiloDto> Visitas)> ObtenerEventosAsync(
        IReadOnlyList<EventoCrudo> eventosCrudos, IReadOnlyList<LineaReclamada> lineasReclamadas,
        Dictionary<Guid, string> actualizacionesPorDocumento, Dictionary<Guid, string> nombresCentro, CarteraEnMemoria cartera, CancellationToken cancellationToken)
    {
        if (eventosCrudos.Count == 0) return ([], []);

        // D6=a: al Tenant solo Inbound no se le proyectan Visitas ni sus Centros, que son de Outbound; el evento queda con
        // su texto genérico.
        var visitaIds = AmbitoComunicacionesSoloInbound.Activo
            ? []
            : eventosCrudos.Where(e => e.Tipo == TipoEventoConversacion.VisitaCreada).Select(e => e.ReferenciaId).ToList();
        var visitas = visitaIds.Count == 0 ? [] : await visitasContext.Visitas
            .Where(v => visitaIds.Contains(v.Id))
            .Select(v => new VisitaResumenParaEvento(v.Id, v.CentroId, v.FechaInicio, v.FechaFin, v.EstaCancelada))
            .ToDictionaryAsync(v => v.Id, cancellationToken);

        foreach (var visita in visitas.Values.ToList())
        {
            if (!await cartera.CentroVisibleAsync(visita.CentroId, cancellationToken))
                visitas.Remove(visita.Id);
        }

        var centroIds = visitas.Values.Select(v => v.CentroId).Distinct().ToList();
        await CompletarNombresAsync(nombresCentro, centroIds, faltan => centrosContext.Centros
            .Where(x => faltan.Contains(x.Id))
            .Select(x => new { x.Id, x.Nombre })
            .ToDictionaryAsync(x => x.Id, x => x.Nombre, cancellationToken));

        // El total describe el envío histórico completo. Si alguna línea está restringida, queda el hecho del envío.
        var documentosPorReclamacion = new Dictionary<Guid, int>();
        foreach (var grupo in lineasReclamadas.GroupBy(d => d.ReclamacionId))
        {
            var total = 0;
            foreach (var linea in grupo)
            {
                if ((linea.DocumentoId is { } documentoId && !actualizacionesPorDocumento.ContainsKey(documentoId)) ||
                    (linea.TrabajadorId is { } trabajadorId && !await cartera.TrabajadorVisibleAsync(trabajadorId, cancellationToken)))
                {
                    total = 0;
                    break;
                }
                total++;
            }
            if (total > 0) documentosPorReclamacion.Add(grupo.Key, total);
        }

        var plantillaIds = eventosCrudos.Where(e => e.Tipo == TipoEventoConversacion.PlantillaAplicada).Select(e => e.ReferenciaId).ToList();
        var titulosPlantilla = plantillaIds.Count == 0 ? [] : await comunicacionesContext.MacrosRespuesta
            .AsNoTracking()
            .Where(m => plantillaIds.Contains(m.Id))
            .ToDictionaryAsync(m => m.Id, m => m.Titulo, cancellationToken);

        var visitasDelHilo = visitas.Values
            .Where(v => !v.EstaCancelada && nombresCentro.ContainsKey(v.CentroId))
            .OrderBy(v => v.FechaInicio).ThenBy(v => v.Id)
            .Select(v => new VisitaDelHiloDto(v.Id, nombresCentro[v.CentroId], v.FechaInicio, v.FechaFin, v.CentroId))
            .ToList();

        var eventos = eventosCrudos.Select(e =>
        {
            Guid? referenciaVisible = e.Tipo switch
            {
                TipoEventoConversacion.DocumentoActualizado when !actualizacionesPorDocumento.ContainsKey(e.ReferenciaId) => null,
                TipoEventoConversacion.VisitaCreada when !visitas.ContainsKey(e.ReferenciaId) => null,
                _ => e.ReferenciaId
            };
            var descripcion = e.Tipo == TipoEventoConversacion.PlantillaAplicada
                ? $"Se aplicó la plantilla {titulosPlantilla.GetValueOrDefault(e.ReferenciaId, "eliminada")} al borrador."
                : DescribirEvento(e.Tipo, e.ReferenciaId, visitas, nombresCentro, actualizacionesPorDocumento, documentosPorReclamacion);
            return new EventoDetalleDto(e.Id, e.Tipo, referenciaVisible, e.FechaUtc, descripcion);
        }).ToList();
        return (eventos, visitasDelHilo);
    }

    private record EventoCrudo(Guid Id, TipoEventoConversacion Tipo, Guid ReferenciaId, DateTime FechaUtc);
    private record LineaReclamada(Guid ReclamacionId, Guid? DocumentoId, Guid? TrabajadorId);
    private record VisitaResumenParaEvento(Guid Id, Guid CentroId, DateOnly FechaInicio, DateOnly FechaFin, bool EstaCancelada);

    private static string DescribirEvento(
        TipoEventoConversacion tipo, Guid referenciaId,
        Dictionary<Guid, VisitaResumenParaEvento> visitasPorId, Dictionary<Guid, string> nombresCentroVisita,
        Dictionary<Guid, string> actualizacionesPorDocumento,
        Dictionary<Guid, int> documentosPorReclamacion) => tipo switch
        {
            TipoEventoConversacion.VisitaCreada when visitasPorId.TryGetValue(referenciaId, out var visita) =>
                $"Se ha creado una visita en {nombresCentroVisita.GetValueOrDefault(visita.CentroId, "el centro")} para el {FormatearRangoFechas(visita.FechaInicio, visita.FechaFin)}.",
            TipoEventoConversacion.VisitaCreada => "Se ha creado una visita a partir de esta conversación.",

            TipoEventoConversacion.DocumentoActualizado => actualizacionesPorDocumento.GetValueOrDefault(
                referenciaId, "Se ha actualizado un documento a partir de esta conversación."),

            TipoEventoConversacion.ConversacionVinculada => "Se vinculó otra conversación a este hilo (Conversation Matching Engine).",

            TipoEventoConversacion.ReclamacionEnviada when documentosPorReclamacion.TryGetValue(referenciaId, out var total) =>
                total == 1
                    ? "Se reclamó 1 documento pendiente por esta conversación."
                    : $"Se reclamaron {total} documentos pendientes por esta conversación.",
            TipoEventoConversacion.ReclamacionEnviada => "Se envió una reclamación documental por esta conversación.",

            TipoEventoConversacion.AdjuntoRechazado => "Se rechazó un adjunto de esta conversación.",
            TipoEventoConversacion.AdjuntoDescartado => "Se descartó un adjunto de esta conversación.",
            TipoEventoConversacion.AdjuntoReabierto => "Un adjunto de esta conversación volvió a quedar pendiente.",
            TipoEventoConversacion.AdjuntoDividido => "Se dividió un adjunto PDF de esta conversación.",
            TipoEventoConversacion.AdjuntosSinGuardar =>
                "Faltan archivos de un correo recibido: no se han podido guardar aquí.",
            TipoEventoConversacion.CorreoSinCompletar =>
                "Un correo recibido no se ha terminado de procesar: pueden faltar participantes y propuestas.",

            _ => "Evento del sistema."
        };

    private static string FormatearRangoFechas(DateOnly inicio, DateOnly fin) =>
        inicio == fin ? inicio.ToString("dd/MM/yyyy") : $"{inicio:dd/MM/yyyy} - {fin:dd/MM/yyyy}";
}
