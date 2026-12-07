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
public record AdjuntoDetalleDto(Guid Id, string NombreArchivo, string TipoContenido, long TamanoBytes);

/// <summary>Solo se expone mientras está pendiente (Resuelta = false) — ver ObtenerConversacionPorIdQueryHandler.</summary>
public record SugerenciaVisitaDetalleDto(
    Guid Id, Guid? CentroId, string? CentroNombre, DateOnly? FechaInicioSugerida, DateOnly? FechaFinSugerida, string Resumen,
    int Confianza, int ConfianzaCentro, int ConfianzaFechas);

/// <summary>
/// Un ítem (DetalleSugerenciaGestionCorreo) todavía sin resolver — mismo criterio de "solo pendiente"
/// que SugerenciaVisitaDetalleDto. <paramref name="Id"/> es el ítem, no la sugerencia completa: un
/// mensaje puede tener varios (notificación en bloque, ronda de reducción de ruido en
/// Comunicaciones) — <paramref name="Resumen"/>/<paramref name="Confianza"/> son del mensaje
/// completo y se repiten en cada ítem que le pertenece.
/// </summary>
public record SugerenciaGestionDetalleDto(
    Guid Id, Guid? TrabajadorId, string? TrabajadorNombre, Guid? TipoDocumentoId, string? TipoDocumentoNombre, string Resumen,
    int Confianza, int ConfianzaTrabajador, int ConfianzaTipoDocumento);

/// <summary>
/// <paramref name="MotivoRuido"/>/<paramref name="RuidoConfirmadoManualmente"/> vienen de
/// <see cref="ClasificacionRuidoMensaje"/> (ronda de reducción de ruido en Comunicaciones).
/// <paramref name="TieneSoloRepeticionesPendientes"/> es distinto: true cuando el mensaje tiene
/// ítems de gestión pendientes (<see cref="SugerenciasGestion"/> no vacío) y TODOS están marcados
/// como repetición de un pendiente ya reclamado (<c>ClasificacionRuidoDetalleGestion</c>) — un
/// mensaje con un ítem repetido y uno genuinamente nuevo no cuenta como ruido, solo cuando no queda
/// nada nuevo que atender.
/// </summary>
public record MensajeDetalleDto(
    Guid Id, DireccionMensaje Direccion, CanalConversacion Canal, string Remitente, string CuerpoHtml, DateTime FechaUtc,
    IReadOnlyList<AdjuntoDetalleDto> Adjuntos, SugerenciaVisitaDetalleDto? SugerenciaVisita,
    IReadOnlyList<SugerenciaGestionDetalleDto> SugerenciasGestion, EstadoEntregaMensaje? EstadoEntrega = null, string? ErrorEntrega = null,
    MotivoRuidoMensaje MotivoRuido = MotivoRuidoMensaje.Ninguno, bool RuidoConfirmadoManualmente = false,
    bool TieneSoloRepeticionesPendientes = false);

public record ParticipanteDetalleDto(
    Guid Id, string Email, RolParticipante Rol, TipoParticipanteOrigen TipoOrigen, Guid? EntidadRelacionadaId);

/// <summary>
/// Entrada "Sistema/Evento" del Unified Timeline (Project-Hydra-Negocio/tecnico/docs/COMUNICACIONES.md
/// § 12.3/§ 16.7). <paramref name="Descripcion"/> se calcula aquí, en el
/// momento de leer — EventoConversacion no la guarda para no quedar
/// desfasada si la entidad referenciada cambia después.
/// </summary>
public record EventoDetalleDto(Guid Id, TipoEventoConversacion Tipo, Guid ReferenciaId, DateTime FechaUtc, string Descripcion);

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
/// y, vía ReclamacionesDocumentalesDocumento, ReclamacionEnviada) — un gestor
/// ya confirmó que el documento salió de esta conversación.
/// <see cref="CandidatoIA"/> viene de DetalleSugerenciaGestionCorreo pendiente
/// — la IA detectó un TipoDocumento/Trabajador candidato en un mensaje, pero
/// no hay Documento concreto todavía.
/// <see cref="DelPropietario"/> es el fallback cuando no hay señal directa:
/// documentos del Trabajador/Empresa que participan en el hilo, no
/// necesariamente relevantes a esta conversación en concreto.
/// </summary>
public enum NivelConfianzaDocumentoCitado { Confirmado, CandidatoIA, DelPropietario }

public record DocumentoCitadoDetalleDto(
    Guid? DocumentoId, string TipoDocumentoNombre, string? PropietarioNombre, DateOnly? FechaVencimiento,
    NivelConfianzaDocumentoCitado Nivel);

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
    CanalConversacion Canal = CanalConversacion.Correo,
    string? TelefonoContacto = null,
    DateTime? FechaUltimoMensajeEntranteUtc = null,
    SugerenciaVinculacionDetalleDto? SugerenciaVinculacion = null,
    bool EsConversacionInformativaPreCae = false,
    string? ResumenRelevanciaCae = null,
    PrioridadConversacion Prioridad = PrioridadConversacion.Normal,
    long NumeroTicket = 0,
    Guid? ConexionEntradaId = null);

public class ObtenerConversacionPorIdQueryHandler(
    ICentrosQueryContext centrosContext, IComunicacionesQueryContext comunicacionesContext,
    ITrabajadoresQueryContext trabajadoresContext, ITiposDocumentoQueryContext tiposDocumentoContext,
    IVisitasQueryContext visitasContext, IDocumentosQueryContext documentosContext, IEmpresasQueryContext empresasContext,
    IReclamacionesQueryContext reclamacionesContext,
    IAlcanceDatosService alcanceDatos, ISanitizadorHtmlService sanitizadorHtml,
    IMotorCoincidenciaConversacionesService motorCoincidencia,
    IPoliticaNotaInterna politicaNotaInterna)
    : IRequestHandler<ObtenerConversacionPorIdQuery, ConversacionDetalleDto?>
{
    public async Task<ConversacionDetalleDto?> Handle(ObtenerConversacionPorIdQuery request, CancellationToken cancellationToken)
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
                c.ConexionIntegracionId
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

        // Se materializa antes de proyectar al DTO porque el saneado corre en
        // memoria: no hay forma de traducir el sanitizador a SQL.
        var mensajesCrudos = await comunicacionesContext.Mensajes
            .Where(m => m.ConversacionId == request.Id)
            .OrderBy(m => m.FechaUtc)
            .Select(m => new { m.Id, m.Direccion, m.Canal, m.Remitente, m.CuerpoHtml, m.FechaUtc, m.EstadoEntrega, m.ErrorEntrega })
            .ToListAsync(cancellationToken);

        var adjuntosPorMensaje = (await comunicacionesContext.AdjuntosMensaje
            .Where(a => mensajesCrudos.Select(m => m.Id).Contains(a.MensajeId))
            .Select(a => new { a.MensajeId, a.Id, a.NombreArchivo, a.TipoContenido, a.TamanoBytes })
            .ToListAsync(cancellationToken))
            .GroupBy(a => a.MensajeId)
            .ToDictionary(g => g.Key, g => g.Select(a => new AdjuntoDetalleDto(a.Id, a.NombreArchivo, a.TipoContenido, a.TamanoBytes)).ToList());

        // D6=a: al Tenant solo Inbound (AmbitoComunicacionesSoloInbound) no se le proyectan las sugerencias de Visita ni las
        // de Gestión pendientes: son de Outbound, y llevan el Centro, sus fechas, el Trabajador y el tipo de documento.
        // Coherente con PeticionDeOutbound, que le cierra ObtenerSugerenciaVisitaCorreo y sus pendientes.
        var sinSugerencias = AmbitoComunicacionesSoloInbound.Activo;

        var sugerenciasPendientes = sinSugerencias ? [] : await comunicacionesContext.SugerenciasVisitaCorreo
            .Where(s => mensajesCrudos.Select(m => m.Id).Contains(s.MensajeId) && !s.Resuelta)
            .ToListAsync(cancellationToken);

        var centroIdsSugeridos = sugerenciasPendientes.Where(s => s.CentroId is not null).Select(s => s.CentroId!.Value).ToList();
        var nombresCentro = await centrosContext.Centros
            .Where(c => centroIdsSugeridos.Contains(c.Id))
            .Select(c => new { c.Id, c.Nombre })
            .ToDictionaryAsync(c => c.Id, c => c.Nombre, cancellationToken);

        var sugerenciasPorMensaje = sugerenciasPendientes.ToDictionary(
            s => s.MensajeId,
            s => new SugerenciaVisitaDetalleDto(
                s.Id, s.CentroId, s.CentroId is not null ? nombresCentro.GetValueOrDefault(s.CentroId.Value) : null,
                s.FechaInicioSugerida, s.FechaFinSugerida, s.Resumen, s.Confianza, s.ConfianzaCentro, s.ConfianzaFechas));

        var sugerenciasGestionPendientes = sinSugerencias ? [] : await comunicacionesContext.SugerenciasGestionCorreo
            .Where(s => mensajesCrudos.Select(m => m.Id).Contains(s.MensajeId))
            .Select(s => new { s.Id, s.MensajeId, s.Resumen, s.Confianza })
            .ToListAsync(cancellationToken);

        var sugerenciaGestionIds = sugerenciasGestionPendientes.Select(s => s.Id).ToList();
        var detallesPendientes = await comunicacionesContext.DetallesSugerenciaGestionCorreo
            .Where(d => sugerenciaGestionIds.Contains(d.SugerenciaGestionCorreoId) && !d.Resuelta)
            .ToListAsync(cancellationToken);

        var trabajadorIdsSugeridos = detallesPendientes.Where(d => d.TrabajadorId is not null).Select(d => d.TrabajadorId!.Value).ToList();
        var nombresTrabajador = await trabajadoresContext.Trabajadores
            .Where(t => trabajadorIdsSugeridos.Contains(t.Id))
            .Select(t => new { t.Id, Nombre = t.Nombre + " " + t.Apellidos })
            .ToDictionaryAsync(t => t.Id, t => t.Nombre, cancellationToken);

        var tipoDocumentoIdsSugeridos = detallesPendientes.Where(d => d.TipoDocumentoId is not null).Select(d => d.TipoDocumentoId!.Value).ToList();
        var nombresTipoDocumento = await tiposDocumentoContext.TiposDocumento
            .Where(t => tipoDocumentoIdsSugeridos.Contains(t.Id))
            .Select(t => new { t.Id, t.Nombre })
            .ToDictionaryAsync(t => t.Id, t => t.Nombre, cancellationToken);

        var sugerenciasGestionPorMensaje = sugerenciasGestionPendientes
            .Join(detallesPendientes, s => s.Id, d => d.SugerenciaGestionCorreoId, (s, d) => new { Sugerencia = s, Detalle = d })
            .GroupBy(x => x.Sugerencia.MensajeId)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<SugerenciaGestionDetalleDto>)g
                    .Select(x => new SugerenciaGestionDetalleDto(
                        x.Detalle.Id,
                        x.Detalle.TrabajadorId, x.Detalle.TrabajadorId is not null ? nombresTrabajador.GetValueOrDefault(x.Detalle.TrabajadorId.Value) : null,
                        x.Detalle.TipoDocumentoId, x.Detalle.TipoDocumentoId is not null ? nombresTipoDocumento.GetValueOrDefault(x.Detalle.TipoDocumentoId.Value) : null,
                        x.Sugerencia.Resumen, x.Sugerencia.Confianza, x.Detalle.ConfianzaTrabajador, x.Detalle.ConfianzaTipoDocumento))
                    .ToList());

        var mensajeIds = mensajesCrudos.Select(m => m.Id).ToList();

        var clasificacionesMensaje = await comunicacionesContext.ClasificacionesRuidoMensaje
            .Where(c => mensajeIds.Contains(c.MensajeId))
            .Select(c => new { c.MensajeId, c.Motivo, c.ConfirmadaManualmente })
            .ToDictionaryAsync(c => c.MensajeId, cancellationToken);

        // Ronda de reducción de ruido en Comunicaciones: un mensaje tiene "solo repeticiones
        // pendientes" cuando ninguno de sus ítems de gestión pendientes es genuinamente nuevo — se
        // reutiliza el mismo join sugerenciasGestionPendientes/detallesPendientes que ya construye
        // sugerenciasGestionPorMensaje, no una consulta aparte.
        var detalleIdsPendientes = detallesPendientes.Select(d => d.Id).ToList();
        var detalleIdsRepeticion = (await comunicacionesContext.ClasificacionesRuidoDetalleGestion
            .Where(c => detalleIdsPendientes.Contains(c.DetalleSugerenciaGestionCorreoId) && !c.ConfirmadaManualmente)
            .Select(c => c.DetalleSugerenciaGestionCorreoId)
            .ToListAsync(cancellationToken))
            .ToHashSet();

        var soloRepeticionesPorMensaje = sugerenciasGestionPendientes
            .Join(detallesPendientes, s => s.Id, d => d.SugerenciaGestionCorreoId, (s, d) => new { s.MensajeId, DetalleId = d.Id })
            .GroupBy(x => x.MensajeId)
            .ToDictionary(g => g.Key, g => g.All(x => detalleIdsRepeticion.Contains(x.DetalleId)));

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
                    soloRepeticionesPorMensaje.GetValueOrDefault(m.Id));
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

        var eventos = await ObtenerEventosAsync(request.Id, cancellationToken);
        var sugerenciaVinculacion = await ObtenerSugerenciaVinculacionAsync(
            conversacion.Id, conversacion.ClienteId, conversacion.Canal, conversacion.Estado, conversacion.FechaUltimoMensajeUtc, cancellationToken);
        var documentosCitados = await ObtenerDocumentosCitadosAsync(
            request.Id, participantes, mensajes.SelectMany(m => m.SugerenciasGestion).ToList(), cancellationToken);

        return new ConversacionDetalleDto(
            conversacion.Id, conversacion.ClienteId, conversacion.ClienteRazonSocial, conversacion.Asunto,
            conversacion.Estado, conversacion.EjecutivoAsignadoId, conversacion.Etiquetas, conversacion.FechaUltimoMensajeUtc,
            mensajes, participantes, eventos, documentosCitados, conversacion.Canal, conversacion.TelefonoContacto,
            conversacion.FechaUltimoMensajeEntranteUtc, sugerenciaVinculacion, esConversacionInformativaPreCae,
            esConversacionInformativaPreCae ? clasificacionRelevancia!.Resumen : null, conversacion.Prioridad,
            conversacion.NumeroTicket,
            conversacion.ConexionIntegracionId);
    }

    /// <summary>
    /// "Documentos citados" del panel de contexto (ver DocumentoCitadoDetalleDto) — tres
    /// consultas independientes, una por nivel de certeza, unidas al final. No hay tabla que
    /// junte esto hoy, así que se recalcula en cada lectura, igual que ObtenerEventosAsync.
    /// </summary>
    private const int MaximoDocumentosDelPropietario = 5;

    private async Task<IReadOnlyList<DocumentoCitadoDetalleDto>> ObtenerDocumentosCitadosAsync(
        Guid conversacionId, IReadOnlyList<ParticipanteDetalleDto> participantes,
        IReadOnlyList<SugerenciaGestionDetalleDto> sugerenciasGestion, CancellationToken cancellationToken)
    {
        var eventosDocumentales = await comunicacionesContext.EventosConversacion
            .Where(e => e.ConversacionId == conversacionId &&
                (e.Tipo == TipoEventoConversacion.DocumentoActualizado || e.Tipo == TipoEventoConversacion.ReclamacionEnviada))
            .Select(e => new { e.Tipo, e.ReferenciaId })
            .ToListAsync(cancellationToken);

        var reclamacionIds = eventosDocumentales
            .Where(e => e.Tipo == TipoEventoConversacion.ReclamacionEnviada)
            .Select(e => e.ReferenciaId)
            .ToList();
        var documentoIdsReclamados = reclamacionIds.Count == 0
            ? []
            // Solo las líneas con Documento: un documento que faltaba al reclamar no tiene a qué citar.
            : await reclamacionesContext.ReclamacionesDocumentalesDocumento
                .Where(d => reclamacionIds.Contains(d.ReclamacionDocumentalId) && d.DocumentoId != null)
                .Select(d => d.DocumentoId!.Value)
                .ToListAsync(cancellationToken);

        var documentoIdsConfirmados = eventosDocumentales
            .Where(e => e.Tipo == TipoEventoConversacion.DocumentoActualizado)
            .Select(e => e.ReferenciaId)
            .Concat(documentoIdsReclamados)
            .Distinct()
            .ToList();

        // Nivel DelPropietario: fallback cuando no hay señal directa — documentos del
        // Trabajador/Empresa que participan en el hilo, acotados a los que vencen antes (los
        // más accionables), sin repetir lo que ya salió como Confirmado.
        var trabajadorIds = participantes
            .Where(p => p.TipoOrigen == TipoParticipanteOrigen.Trabajador && p.EntidadRelacionadaId is not null)
            .Select(p => p.EntidadRelacionadaId!.Value).Distinct().ToList();
        var empresaIds = participantes
            .Where(p => p.TipoOrigen == TipoParticipanteOrigen.Empresa && p.EntidadRelacionadaId is not null)
            .Select(p => p.EntidadRelacionadaId!.Value).Distinct().ToList();

        var documentoIdsDelPropietario = trabajadorIds.Count == 0 && empresaIds.Count == 0
            ? []
            : await documentosContext.Documentos.Operativos()
                .Where(d => (d.TrabajadorId != null && trabajadorIds.Contains(d.TrabajadorId.Value))
                    || (d.EmpresaId != null && empresaIds.Contains(d.EmpresaId.Value)))
                .Where(d => !documentoIdsConfirmados.Contains(d.Id))
                // Primero lo fechado (por vencimiento), luego lo que está sin
                // confirmar —el Gestor CAE aún tiene que anotarlo— y al final
                // lo confirmado como que no caduca.
                .OrderBy(d => d.EstadoVigencia == EstadoVigenciaDocumento.VenceEnFecha ? 0
                    : d.EstadoVigencia == EstadoVigenciaDocumento.SinConfirmar ? 1 : 2)
                .ThenBy(d => d.FechaVencimiento)
                .Take(MaximoDocumentosDelPropietario)
                .Select(d => d.Id)
                .ToListAsync(cancellationToken);

        var todosLosDocumentoIds = documentoIdsConfirmados.Concat(documentoIdsDelPropietario).Distinct().ToList();
        var documentos = await documentosContext.Documentos
            .Where(d => todosLosDocumentoIds.Contains(d.Id))
            .Select(d => new { d.Id, d.TipoDocumentoId, d.TrabajadorId, d.EmpresaId, d.FechaVencimiento })
            .ToDictionaryAsync(d => d.Id, cancellationToken);

        var tipoDocumentoIds = documentos.Values.Select(d => d.TipoDocumentoId).Distinct().ToList();
        var nombresTipoDocumento = await tiposDocumentoContext.TiposDocumento
            .Where(t => tipoDocumentoIds.Contains(t.Id))
            .Select(t => new { t.Id, t.Nombre })
            .ToDictionaryAsync(t => t.Id, t => t.Nombre, cancellationToken);

        var trabajadorIdsDocumentos = documentos.Values.Where(d => d.TrabajadorId is not null).Select(d => d.TrabajadorId!.Value).Distinct().ToList();
        var nombresTrabajadorDocumentos = await trabajadoresContext.Trabajadores
            .Where(t => trabajadorIdsDocumentos.Contains(t.Id))
            .Select(t => new { t.Id, Nombre = t.Nombre + " " + t.Apellidos })
            .ToDictionaryAsync(t => t.Id, t => t.Nombre, cancellationToken);

        var empresaIdsDocumentos = documentos.Values.Where(d => d.EmpresaId is not null).Select(d => d.EmpresaId!.Value).Distinct().ToList();
        var nombresEmpresaDocumentos = await empresasContext.Empresas
            .Where(e => empresaIdsDocumentos.Contains(e.Id))
            .Select(e => new { e.Id, e.RazonSocial })
            .ToDictionaryAsync(e => e.Id, e => e.RazonSocial, cancellationToken);

        string? NombrePropietario(Guid tipoDocumentoId, Guid? trabajadorId, Guid? empresaId) =>
            trabajadorId is { } t ? nombresTrabajadorDocumentos.GetValueOrDefault(t)
                : empresaId is { } e ? nombresEmpresaDocumentos.GetValueOrDefault(e)
                : null;

        var resultado = new List<DocumentoCitadoDetalleDto>();

        foreach (var documentoId in documentoIdsConfirmados)
        {
            if (!documentos.TryGetValue(documentoId, out var documento)) continue;
            resultado.Add(new DocumentoCitadoDetalleDto(
                documento.Id, nombresTipoDocumento.GetValueOrDefault(documento.TipoDocumentoId, "Documento"),
                NombrePropietario(documento.TipoDocumentoId, documento.TrabajadorId, documento.EmpresaId),
                documento.FechaVencimiento, NivelConfianzaDocumentoCitado.Confirmado));
        }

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

        foreach (var documentoId in documentoIdsDelPropietario)
        {
            if (!documentos.TryGetValue(documentoId, out var documento)) continue;
            resultado.Add(new DocumentoCitadoDetalleDto(
                documento.Id, nombresTipoDocumento.GetValueOrDefault(documento.TipoDocumentoId, "Documento"),
                NombrePropietario(documento.TipoDocumentoId, documento.TrabajadorId, documento.EmpresaId),
                documento.FechaVencimiento, NivelConfianzaDocumentoCitado.DelPropietario));
        }

        return resultado;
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

    private async Task<IReadOnlyList<EventoDetalleDto>> ObtenerEventosAsync(Guid conversacionId, CancellationToken cancellationToken)
    {
        var eventosCrudos = await comunicacionesContext.EventosConversacion
            .Where(e => e.ConversacionId == conversacionId)
            .Select(e => new { e.Id, e.Tipo, e.ReferenciaId, e.FechaUtc })
            .ToListAsync(cancellationToken);

        // Cómo se reparte lo recibido es triaje interno, igual que ObtenerRepartoAdjuntosQuery.
        if (!await politicaNotaInterna.PuedeLeerAsync(cancellationToken))
            eventosCrudos.RemoveAll(e => e.Tipo is TipoEventoConversacion.AdjuntoRechazado or TipoEventoConversacion.AdjuntoDescartado
                or TipoEventoConversacion.AdjuntoReabierto or TipoEventoConversacion.AdjuntoDividido);

        if (eventosCrudos.Count == 0) return [];

        // D6=a: al Tenant solo Inbound no se le proyectan Visitas ni sus Centros, que son de Outbound; el evento queda con
        // su texto genérico.
        var visitaIds = AmbitoComunicacionesSoloInbound.Activo
            ? []
            : eventosCrudos.Where(e => e.Tipo == TipoEventoConversacion.VisitaCreada).Select(e => e.ReferenciaId).ToList();
        var visitas = await visitasContext.Visitas
            .Where(v => visitaIds.Contains(v.Id))
            .Select(v => new VisitaResumenParaEvento(v.Id, v.CentroId, v.FechaInicio, v.FechaFin))
            .ToDictionaryAsync(v => v.Id, cancellationToken);

        var centroIds = visitas.Values.Select(v => v.CentroId).Distinct().ToList();
        var nombresCentroVisita = await centrosContext.Centros
            .Where(c => centroIds.Contains(c.Id))
            .Select(c => new { c.Id, c.Nombre })
            .ToDictionaryAsync(c => c.Id, c => c.Nombre, cancellationToken);

        var documentoIds = eventosCrudos.Where(e => e.Tipo == TipoEventoConversacion.DocumentoActualizado).Select(e => e.ReferenciaId).ToList();
        var documentos = await documentosContext.Documentos
            .Where(d => documentoIds.Contains(d.Id))
            .Select(d => new DocumentoResumenParaEvento(d.Id, d.TipoDocumentoId, d.TrabajadorId, d.EmpresaId))
            .ToDictionaryAsync(d => d.Id, cancellationToken);

        var tipoDocumentoIdsEventos = documentos.Values.Select(d => d.TipoDocumentoId).Distinct().ToList();
        var nombresTipoDocumentoEventos = await tiposDocumentoContext.TiposDocumento
            .Where(t => tipoDocumentoIdsEventos.Contains(t.Id))
            .Select(t => new { t.Id, t.Nombre })
            .ToDictionaryAsync(t => t.Id, t => t.Nombre, cancellationToken);

        var trabajadorIdsDocumentos = documentos.Values.Where(d => d.TrabajadorId is not null).Select(d => d.TrabajadorId!.Value).ToList();
        var nombresTrabajadorDocumentos = await trabajadoresContext.Trabajadores
            .Where(t => trabajadorIdsDocumentos.Contains(t.Id))
            .Select(t => new { t.Id, Nombre = t.Nombre + " " + t.Apellidos })
            .ToDictionaryAsync(t => t.Id, t => t.Nombre, cancellationToken);

        var empresaIdsDocumentos = documentos.Values.Where(d => d.EmpresaId is not null).Select(d => d.EmpresaId!.Value).ToList();
        var nombresEmpresaDocumentos = await empresasContext.Empresas
            .Where(e => empresaIdsDocumentos.Contains(e.Id))
            .Select(e => new { e.Id, e.RazonSocial })
            .ToDictionaryAsync(e => e.Id, e => e.RazonSocial, cancellationToken);

        // Cuántos documentos llevaba cada lote reclamado — es lo único que hace
        // falta para describirlo; el detalle vive en /documentos.
        var reclamacionIds = eventosCrudos.Where(e => e.Tipo == TipoEventoConversacion.ReclamacionEnviada).Select(e => e.ReferenciaId).ToList();
        var documentosPorReclamacion = await reclamacionesContext.ReclamacionesDocumentalesDocumento
            .Where(d => reclamacionIds.Contains(d.ReclamacionDocumentalId))
            .GroupBy(d => d.ReclamacionDocumentalId)
            .Select(g => new { ReclamacionId = g.Key, Total = g.Count() })
            .ToDictionaryAsync(x => x.ReclamacionId, x => x.Total, cancellationToken);

        var plantillaIds = eventosCrudos.Where(e => e.Tipo == TipoEventoConversacion.PlantillaAplicada).Select(e => e.ReferenciaId).ToList();
        var titulosPlantilla = await comunicacionesContext.MacrosRespuesta
            .Where(m => plantillaIds.Contains(m.Id))
            .ToDictionaryAsync(m => m.Id, m => m.Titulo, cancellationToken);

        return eventosCrudos.Select(e => new EventoDetalleDto(e.Id, e.Tipo, e.ReferenciaId, e.FechaUtc,
            e.Tipo == TipoEventoConversacion.PlantillaAplicada
                ? $"Se aplicó la plantilla {titulosPlantilla.GetValueOrDefault(e.ReferenciaId, "eliminada")} al borrador."
                : DescribirEvento(
            e.Tipo, e.ReferenciaId, visitas, nombresCentroVisita, documentos, nombresTipoDocumentoEventos,
            nombresTrabajadorDocumentos, nombresEmpresaDocumentos, documentosPorReclamacion))).ToList();
    }

    private record VisitaResumenParaEvento(Guid Id, Guid CentroId, DateOnly FechaInicio, DateOnly FechaFin);

    private record DocumentoResumenParaEvento(Guid Id, Guid TipoDocumentoId, Guid? TrabajadorId, Guid? EmpresaId);

    private static string DescribirEvento(
        TipoEventoConversacion tipo, Guid referenciaId,
        Dictionary<Guid, VisitaResumenParaEvento> visitasPorId, Dictionary<Guid, string> nombresCentroVisita,
        Dictionary<Guid, DocumentoResumenParaEvento> documentosPorId, Dictionary<Guid, string> nombresTipoDocumento,
        Dictionary<Guid, string> nombresTrabajador, Dictionary<Guid, string> nombresEmpresa,
        Dictionary<Guid, int> documentosPorReclamacion) => tipo switch
        {
            TipoEventoConversacion.VisitaCreada when visitasPorId.TryGetValue(referenciaId, out var visita) =>
                $"Se ha creado una visita en {nombresCentroVisita.GetValueOrDefault(visita.CentroId, "el centro")} para el {FormatearRangoFechas(visita.FechaInicio, visita.FechaFin)}.",
            TipoEventoConversacion.VisitaCreada => "Se ha creado una visita a partir de esta conversación.",

            TipoEventoConversacion.DocumentoActualizado when documentosPorId.TryGetValue(referenciaId, out var documento) =>
                $"Se ha actualizado el documento {nombresTipoDocumento.GetValueOrDefault(documento.TipoDocumentoId, "sin tipo")} de "
                    + (documento.TrabajadorId is { } trabajadorId
                        ? nombresTrabajador.GetValueOrDefault(trabajadorId, "un trabajador")
                        : nombresEmpresa.GetValueOrDefault(documento.EmpresaId ?? Guid.Empty, "una empresa"))
                    + ".",
            TipoEventoConversacion.DocumentoActualizado => "Se ha actualizado un documento a partir de esta conversación.",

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

            _ => "Evento del sistema."
        };

    private static string FormatearRangoFechas(DateOnly inicio, DateOnly fin) =>
        inicio == fin ? inicio.ToString("dd/MM/yyyy") : $"{inicio:dd/MM/yyyy} - {fin:dd/MM/yyyy}";
}
