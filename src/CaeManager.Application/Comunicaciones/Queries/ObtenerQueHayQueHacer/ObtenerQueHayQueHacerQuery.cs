using CaeManager.Application.Centros.Queries.ObtenerCanalesGestionDeCentro;
using CaeManager.Application.Comunicaciones.Queries.ObtenerConversacionPorId;
using CaeManager.Application.Comunicaciones.Queries.ObtenerIntencionConversacion;
using CaeManager.Application.Gestiones.Queries.ObtenerGestiones;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.Visitas.Queries.ObtenerDocumentacionVisita;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Gestiones;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Comunicaciones.Queries.ObtenerQueHayQueHacer;

/// <summary>
/// «Qué hay que hacer» (GD-21): la lista de tareas de una gestión, escrita por reglas sobre datos que ya existen. Una
/// sola lista para Comunicaciones (<paramref name="ConversacionId"/>) y para Gestiones (<paramref name="GestionId"/>,
/// que lleva a la conversación de su mensaje de origen). No se guarda nada: cada tarea deja de salir cuando el hecho
/// consta. La IA no redacta ninguna y aquí no se le llama.
///
/// <para>
/// No lee datos de otras pantallas por su cuenta: compone las consultas de cada pantalla de origen, así que cada una
/// aplica su propia regla de visibilidad (cartera, conversación, Centro, módulo). Devuelve <c>null</c> cuando quien
/// consulta no puede abrir la conversación o la Gestión pedida.
/// </para>
/// </summary>
[AreaDelEncargo("Comunicaciones")]
public record ObtenerQueHayQueHacerQuery(Guid? ConversacionId = null, Guid? GestionId = null)
    : IRequest<IReadOnlyList<TareaPorHacerDto>?>;

public enum TipoTareaPorHacer
{
    ContestarMensaje,
    RevisarVisitaPropuesta,
    AveriguarDatosDeVisitaPropuesta,
    RevisarGestionPropuesta,
    AnotarVisitaPedida,
    AveriguarAccesoAlCentro,
    AveriguarQuienEntra,
    ComprobarDocumentacion,
    PedirDocumento,
    RenovarDocumento,
    ConfirmarVigencia,
    CompletarGestion
}

public enum OrigenTareaPorHacer
{
    Mensaje,
    Visita,
    Gestion
}

/// <summary>De dónde sale la tarea: el mensaje, la Visita o la Gestión, con su fecha y el remitente o el Centro.</summary>
public record FuenteTareaPorHacer(OrigenTareaPorHacer Origen, Guid Id, DateOnly Fecha, string? Detalle = null);

/// <summary>El canal principal del Centro: el nombre de la plataforma o las direcciones de correo.</summary>
public record AccesoAlCentro(TipoCanalGestion Tipo, string Destino, string? Contacto);

/// <param name="TrabajadorNombre">Null en un requisito de la Empresa gestionada.</param>
/// <param name="Fecha">Vencimiento del Documento o fecha de entrada propuesta.</param>
public record TareaPorHacerDto(
    TipoTareaPorHacer Tipo, FuenteTareaPorHacer Fuente, Guid? CentroId = null, string? CentroNombre = null,
    Guid? TrabajadorId = null, string? TrabajadorNombre = null, Guid? TipoDocumentoId = null,
    string? TipoDocumentoNombre = null, DateOnly? Fecha = null, AccesoAlCentro? Acceso = null);

public class ObtenerQueHayQueHacerQueryHandler(ISender sender, IComunicacionesQueryContext comunicacionesContext)
    : IRequestHandler<ObtenerQueHayQueHacerQuery, IReadOnlyList<TareaPorHacerDto>?>
{
    // shortcut: una conversación no acumula tantas Gestiones pendientes; si ocurre, filtrar sin paginar.
    private const int MaximoGestiones = 100;

    public async Task<IReadOnlyList<TareaPorHacerDto>?> Handle(ObtenerQueHayQueHacerQuery request, CancellationToken cancellationToken)
    {
        if (request.GestionId is { } gestionId) return await DeGestionAsync(gestionId, cancellationToken);
        return request.ConversacionId is { } conversacionId
            ? await DeConversacionAsync(conversacionId, cancellationToken)
            : null;
    }

    private async Task<IReadOnlyList<TareaPorHacerDto>?> DeGestionAsync(Guid gestionId, CancellationToken cancellationToken)
    {
        var gestion = (await sender.Send(
            new ObtenerGestionesQuery(null, null, null, TamanoPagina: 1, GestionId: gestionId), cancellationToken))
            .Elementos.SingleOrDefault();
        if (gestion is null) return null;

        if (gestion.MensajeOrigenId is { } mensajeId)
        {
            var conversacionId = await comunicacionesContext.Mensajes
                .Where(m => m.Id == mensajeId)
                .Select(m => (Guid?)m.ConversacionId)
                .FirstOrDefaultAsync(cancellationToken);
            // Una conversación que no puede abrir no aporta nada, ni siquiera que existe: queda la Gestión sola.
            if (conversacionId is { } id && await DeConversacionAsync(id, cancellationToken) is { } tareasDelHilo)
                return tareasDelHilo;
        }

        if (gestion.Estado != EstadoGestion.Pendiente) return [];

        var tareas = new List<TareaPorHacerDto>();
        await AnadirGestionPendienteAsync(gestion, tareas, cancellationToken);
        return tareas;
    }

    private async Task<IReadOnlyList<TareaPorHacerDto>?> DeConversacionAsync(Guid conversacionId, CancellationToken cancellationToken)
    {
        var hilo = await sender.Send(new ObtenerConversacionPorIdQuery(conversacionId), cancellationToken);
        if (hilo is null) return null;

        var tareas = new List<TareaPorHacerDto>();
        var viva = hilo.Estado is not (EstadoConversacion.Resuelta or EstadoConversacion.Cerrada);

        // Un acuse, un correo marcado como ruido o una respuesta que no salió no cambian a quién le toca.
        var ultimo = hilo.Mensajes
            .Where(m => !m.EsAutomatico && m.MotivoRuido == MotivoRuidoMensaje.Ninguno
                && m.EstadoEntrega != EstadoEntregaMensaje.Fallido)
            .MaxBy(m => m.FechaUtc);
        if (ultimo is { Direccion: DireccionMensaje.Entrante }
            && hilo.Estado is EstadoConversacion.Abierta or EstadoConversacion.Pendiente)
            tareas.Add(new TareaPorHacerDto(TipoTareaPorHacer.ContestarMensaje, De(ultimo)));

        AnadirPropuestas(hilo, tareas);
        if (viva) await AnadirVisitaPedidaAsync(hilo, tareas, cancellationToken);
        await AnadirVisitasAsync(hilo, tareas, cancellationToken);
        await AnadirGestionesAsync(hilo, tareas, cancellationToken);
        return tareas;
    }

    private static void AnadirPropuestas(ConversacionDetalleDto hilo, List<TareaPorHacerDto> tareas)
    {
        foreach (var mensaje in hilo.Mensajes)
        {
            if (mensaje.SugerenciaVisita is not { } visita) continue;
            var faltanDatos = visita.CentroId is null || visita.FechaInicioSugerida is null;
            tareas.Add(new TareaPorHacerDto(
                faltanDatos ? TipoTareaPorHacer.AveriguarDatosDeVisitaPropuesta : TipoTareaPorHacer.RevisarVisitaPropuesta,
                De(mensaje), visita.CentroId, visita.CentroNombre, Fecha: visita.FechaInicioSugerida));
        }

        var gestiones = hilo.Mensajes
            .Where(m => !m.TieneSoloRepeticionesPendientes)
            .SelectMany(m => m.SugerenciasGestion.Select(s => (Mensaje: m, Sugerencia: s)))
            .DistinctBy(x => (x.Sugerencia.TrabajadorId, x.Sugerencia.TipoDocumentoId));
        foreach (var (mensaje, sugerencia) in gestiones)
            tareas.Add(new TareaPorHacerDto(
                TipoTareaPorHacer.RevisarGestionPropuesta, De(mensaje),
                TrabajadorId: sugerencia.TrabajadorId, TrabajadorNombre: sugerencia.TrabajadorNombre,
                TipoDocumentoId: sugerencia.TipoDocumentoId, TipoDocumentoNombre: sugerencia.TipoDocumentoNombre));
    }

    /// <summary>Piden entrar y del hilo no ha salido ni propuesta ni Visita. Solo con intención confirmada o de confianza alta.</summary>
    private async Task AnadirVisitaPedidaAsync(
        ConversacionDetalleDto hilo, List<TareaPorHacerDto> tareas, CancellationToken cancellationToken)
    {
        if (hilo.Mensajes.Any(m => m.SugerenciaVisita is not null)
            || hilo.Eventos.Any(e => e.Tipo == TipoEventoConversacion.VisitaCreada)) return;

        var primero = hilo.Mensajes
            .Where(m => !m.EsAutomatico && m.Direccion == DireccionMensaje.Entrante)
            .MinBy(m => m.FechaUtc);
        if (primero is null) return;

        var intencion = await sender.Send(new ObtenerIntencionConversacionQuery(hilo.Id), cancellationToken);
        if (intencion is { IntencionActual: IntencionCae.CoordinacionAcceso or IntencionCae.UrgenciaAcceso }
            && (intencion.ConfirmadaPorPersona || intencion.Confianza == ConfianzaIntencion.Alta))
            tareas.Add(new TareaPorHacerDto(TipoTareaPorHacer.AnotarVisitaPedida, De(primero)));
    }

    private async Task AnadirVisitasAsync(
        ConversacionDetalleDto hilo, List<TareaPorHacerDto> tareas, CancellationToken cancellationToken)
    {
        var hoy = DiaDeNegocio.Hoy();
        var accesos = new Dictionary<Guid, AccesoAlCentro?>();
        // Un mismo requisito exigido por dos Visitas es una sola cosa que hacer: se queda la primera en entrar.
        var requisitos = new HashSet<(Guid Titular, Guid TipoDocumentoId)>();

        foreach (var visita in (hilo.Visitas ?? []).Where(v => v.FechaFin >= hoy).OrderBy(v => v.FechaInicio))
        {
            var fuente = new FuenteTareaPorHacer(OrigenTareaPorHacer.Visita, visita.Id, visita.FechaInicio, visita.CentroNombre);
            TareaPorHacerDto Tarea(TipoTareaPorHacer tipo) => new(tipo, fuente, visita.CentroId, visita.CentroNombre);

            var documentacion = await sender.Send(new ObtenerDocumentacionVisitaQuery(visita.Id), cancellationToken);
            if (documentacion is null)
            {
                // Callarlo se leería como «no falta nada».
                tareas.Add(Tarea(TipoTareaPorHacer.ComprobarDocumentacion));
                continue;
            }
            if (!documentacion.RequiereGestionCae) continue;

            if (!accesos.TryGetValue(visita.CentroId, out var acceso))
            {
                acceso = await AccesoAsync(visita.CentroId, cancellationToken);
                accesos[visita.CentroId] = acceso;
                if (acceso is null) tareas.Add(Tarea(TipoTareaPorHacer.AveriguarAccesoAlCentro));
            }

            if (documentacion.Trabajadores.Count == 0 || documentacion.TrabajadoresNoEncontrados > 0)
                tareas.Add(Tarea(TipoTareaPorHacer.AveriguarQuienEntra));

            var secciones = documentacion.Trabajadores
                .Select(t => (Titular: t.TrabajadorId, Trabajador: (TrabajadorDocumentacionDto?)t, t.Documentacion))
                .Prepend((documentacion.EmpresaId, null, documentacion.Empresa));
            foreach (var (titular, trabajador, seccion) in secciones)
                foreach (var documento in seccion.Documentos.DistinctBy(d => d.TipoDocumentoId))
                {
                    TipoTareaPorHacer? tipo = documento.Cobertura switch
                    {
                        CoberturaDeVisita.Falta => TipoTareaPorHacer.PedirDocumento,
                        CoberturaDeVisita.VenceAntes => TipoTareaPorHacer.RenovarDocumento,
                        CoberturaDeVisita.SinConfirmar => TipoTareaPorHacer.ConfirmarVigencia,
                        _ => null
                    };
                    if (tipo is null || !requisitos.Add((titular, documento.TipoDocumentoId))) continue;

                    tareas.Add(Tarea(tipo.Value) with
                    {
                        TrabajadorId = trabajador?.TrabajadorId,
                        TrabajadorNombre = trabajador?.NombreCompleto,
                        TipoDocumentoId = documento.TipoDocumentoId,
                        TipoDocumentoNombre = documento.TipoDocumentoNombre,
                        Fecha = documento.FechaVencimiento,
                        Acceso = acceso
                    });
                }
        }
    }

    private async Task AnadirGestionesAsync(
        ConversacionDetalleDto hilo, List<TareaPorHacerDto> tareas, CancellationToken cancellationToken)
    {
        if (hilo.Mensajes.Count == 0) return;

        var gestiones = await sender.Send(new ObtenerGestionesQuery(
            null, EstadoGestion.Pendiente, null, TamanoPagina: MaximoGestiones,
            MensajeOrigenIds: hilo.Mensajes.Select(m => m.Id).ToList()), cancellationToken);
        foreach (var gestion in gestiones.Elementos.OrderBy(g => g.CreadoEnUtc))
            await AnadirGestionPendienteAsync(gestion, tareas, cancellationToken);
    }

    private async Task AnadirGestionPendienteAsync(
        GestionListaDto gestion, List<TareaPorHacerDto> tareas, CancellationToken cancellationToken)
    {
        var acceso = await AccesoAsync(gestion.CentroId, cancellationToken);
        var fuente = new FuenteTareaPorHacer(
            OrigenTareaPorHacer.Gestion, gestion.Id, Dia(gestion.CreadoEnUtc), gestion.CentroNombre);
        if (acceso is null && !gestion.CentroSinGestionCae
            && !tareas.Any(t => t.Tipo == TipoTareaPorHacer.AveriguarAccesoAlCentro && t.CentroId == gestion.CentroId))
            tareas.Add(new TareaPorHacerDto(
                TipoTareaPorHacer.AveriguarAccesoAlCentro, fuente, gestion.CentroId, gestion.CentroNombre));
        tareas.Add(new TareaPorHacerDto(
            TipoTareaPorHacer.CompletarGestion, fuente, gestion.CentroId, gestion.CentroNombre, gestion.TrabajadorId,
            gestion.TrabajadorNombre, gestion.TipoDocumentoId, gestion.TipoDocumentoNombre, Acceso: acceso));
    }

    // shortcut: solo el canal principal; con varios propósitos por Centro, elegir por el Tipo de documento.
    private async Task<AccesoAlCentro?> AccesoAsync(Guid centroId, CancellationToken cancellationToken)
    {
        var canal = (await sender.Send(new ObtenerCanalesGestionDeCentroQuery(centroId), cancellationToken))
            .FirstOrDefault();
        if (canal is null) return null;

        var destino = canal.Tipo == TipoCanalGestion.Email
            ? canal.EmailsDestinatarios
            : canal.ProveedorPlataformaCaeNombre ?? canal.EtiquetaProposito;
        return string.IsNullOrWhiteSpace(destino) ? null : new AccesoAlCentro(canal.Tipo, destino, canal.NombreContacto);
    }


    private static FuenteTareaPorHacer De(MensajeDetalleDto mensaje) =>
        new(OrigenTareaPorHacer.Mensaje, mensaje.Id, Dia(mensaje.FechaUtc), mensaje.Remitente);

    private static DateOnly Dia(DateTime utc) => DateOnly.FromDateTime(utc.EnHoraPeninsular());
}
