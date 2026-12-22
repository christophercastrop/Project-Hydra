using CaeManager.Application.Centros.Queries.ObtenerCanalesGestionDeCentro;
using CaeManager.Application.Comercial.LineaOutbound;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.Queries.ObtenerConversacionPorId;
using CaeManager.Application.Comunicaciones.Queries.ObtenerIntencionConversacion;
using CaeManager.Application.Gestiones;
using CaeManager.Application.Gestiones.Queries.ObtenerGestiones;
using CaeManager.Application.Plataforma;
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
/// consulta no puede abrir la conversación o la Gestión pedida, y siempre para el Tenant solo Inbound.
/// </para>
///
/// <para>
/// Toda la composición, desde la Gestión pedida hasta la última página de Gestiones, va dentro de una sola instantánea de
/// lectura (<see cref="IComunicacionesQueryContext.EnInstantaneaDeLecturaEstrictaAsync{T}"/>): la visibilidad comprobada y lo
/// que se lee después son del mismo momento, y dentro de una transacción ambiente más débil falla cerrado. Las consultas
/// compuestas leen por el mismo DbContext de la petición y ninguna abre transacción propia ni escribe (la instantánea es de
/// solo lectura). La estrategia de reintentos repite la composición entera, así que no guarda nada de un intento para el
/// siguiente.
/// </para>
///
/// <para>
/// Una Sesión Privilegiada concede la lectura del Tenant objetivo, así que cada intento la revalida contra la base antes de
/// componer. Con una seleccionada que ya no resuelve (cerrada, vencida o con la concesión revocada) devuelve <c>null</c>.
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
/// <param name="Fecha">
/// Fecha de entrada propuesta, o el vencimiento del Documento en ese Centro que obliga a renovarlo. Null en las demás
/// tareas de documento.
/// </param>
public record TareaPorHacerDto(
    TipoTareaPorHacer Tipo, FuenteTareaPorHacer Fuente, Guid? CentroId = null, string? CentroNombre = null,
    Guid? TrabajadorId = null, string? TrabajadorNombre = null, Guid? TipoDocumentoId = null,
    string? TipoDocumentoNombre = null, DateOnly? Fecha = null, AccesoAlCentro? Acceso = null);

public class ObtenerQueHayQueHacerQueryHandler(
    ISender sender, IComunicacionesQueryContext comunicacionesContext, IGestionesQueryContext gestionesContext,
    ITenantActual tenantActual, ITenantSoloInbound tenantSoloInbound, IInvalidadorAlcance invalidadorAlcance,
    ISesionPrivilegiadaActual sesionPrivilegiada, ICoordenadaSesionPrivilegiada coordenadaSesion)
    : IRequestHandler<ObtenerQueHayQueHacerQuery, IReadOnlyList<TareaPorHacerDto>?>
{
    private const int GestionesPorPagina = 100;

    public Task<IReadOnlyList<TareaPorHacerDto>?> Handle(ObtenerQueHayQueHacerQuery request, CancellationToken cancellationToken) =>
        comunicacionesContext.EnInstantaneaDeLecturaEstrictaAsync(async dentro =>
        {
            // La cartera memoizada antes de abrir la instantánea sería una lectura de otro momento.
            invalidadorAlcance.Invalidar();
            // Y la Sesión Privilegiada tiene su propia memo, que Invalidar() no toca: revalidar la deja fresca para el alcance.
            if (coordenadaSesion.HaySeleccionada && await sesionPrivilegiada.RevalidarAsync(dentro) is null) return null;
            return await ComponerAsync(request, dentro);
        }, cancellationToken);

    private async Task<IReadOnlyList<TareaPorHacerDto>?> ComponerAsync(
        ObtenerQueHayQueHacerQuery request, CancellationToken cancellationToken)
    {
        // La lista es de Outbound y las tareas del propio hilo no las filtra ninguna consulta anidada, así que al Tenant
        // propietario solo Inbound se le niega aquí, antes de componer nada. Es la condición comercial y no el papel de quien
        // pregunta: una Sesión Privilegiada sobre ese Tenant tampoco tiene lista.
        if (tenantActual.TenantId is not { } tenantId
            || await tenantSoloInbound.EsSoloInboundAsync(tenantId, cancellationToken))
            return null;

        // Un Centro se consulta una sola vez por petición, lo pida una Visita o una Gestión.
        var accesos = new Dictionary<Guid, AccesoAlCentro?>();
        if (request.GestionId is { } gestionId) return await DeGestionAsync(gestionId, accesos, cancellationToken);
        return request.ConversacionId is { } conversacionId
            ? await DeConversacionAsync(conversacionId, accesos, cancellationToken)
            : null;
    }

    private async Task<IReadOnlyList<TareaPorHacerDto>?> DeGestionAsync(
        Guid gestionId, Dictionary<Guid, AccesoAlCentro?> accesos, CancellationToken cancellationToken)
    {
        var gestion = (await sender.Send(
            new ObtenerGestionesQuery(null, null, null, TamanoPagina: 1, GestionId: gestionId), cancellationToken))
            .Elementos.SingleOrDefault();
        if (gestion is null) return null;

        // El mensaje de origen no viaja en el DTO del listado: quien ve la Gestión puede no poder abrir su conversación.
        // Se lee aquí, de una Gestión que el listado ya ha dado por visible.
        var mensajeOrigenId = await gestionesContext.Gestiones
            .Where(g => g.Id == gestionId)
            .Select(g => g.MensajeOrigenId)
            .FirstOrDefaultAsync(cancellationToken);
        if (mensajeOrigenId is { } mensajeId)
        {
            var conversacionId = await comunicacionesContext.Mensajes
                .Where(m => m.Id == mensajeId)
                .Select(m => (Guid?)m.ConversacionId)
                .FirstOrDefaultAsync(cancellationToken);
            // Una conversación que no puede abrir no aporta nada, ni siquiera que existe: queda la Gestión sola.
            if (conversacionId is { } id && await DeConversacionAsync(id, accesos, cancellationToken) is { } tareasDelHilo)
                return tareasDelHilo;
        }

        if (gestion.Estado != EstadoGestion.Pendiente) return [];

        var tareas = new List<TareaPorHacerDto>();
        await AnadirGestionPendienteAsync(gestion, tareas, accesos, cancellationToken);
        return tareas;
    }

    private async Task<IReadOnlyList<TareaPorHacerDto>?> DeConversacionAsync(
        Guid conversacionId, Dictionary<Guid, AccesoAlCentro?> accesos, CancellationToken cancellationToken)
    {
        var hilo = await sender.Send(new ObtenerConversacionPorIdQuery(conversacionId), cancellationToken);
        if (hilo is null) return null;

        var tareas = new List<TareaPorHacerDto>();
        var viva = hilo.Estado is not (EstadoConversacion.Resuelta or EstadoConversacion.Cerrada);

        // Un acuse, lo que Comunicaciones trata como ruido o una respuesta que no salió no cambian a quién le toca.
        // El hilo llega en orden cronológico, con el mismo desempate que la conversación.
        var ultimo = hilo.Mensajes
            .LastOrDefault(m => !m.EsAutomatico && !m.EsRuidoSinConfirmar && m.EstadoEntrega != EstadoEntregaMensaje.Fallido);
        if (ultimo is { Direccion: DireccionMensaje.Entrante }
            && hilo.Estado is EstadoConversacion.Abierta or EstadoConversacion.Pendiente)
            tareas.Add(new TareaPorHacerDto(TipoTareaPorHacer.ContestarMensaje, De(ultimo)));

        AnadirPropuestas(hilo, tareas);
        if (viva) await AnadirVisitaPedidaAsync(hilo, tareas, cancellationToken);
        await AnadirVisitasAsync(hilo, tareas, accesos, cancellationToken);
        await AnadirGestionesAsync(hilo, tareas, accesos, cancellationToken);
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

        // La repetición se descarta ítem a ítem, antes de fundir: en un mensaje mixto, lo ya reclamado no vuelve a pedirse.
        // Solo son la misma propuesta si constan el mismo Trabajador y el mismo Tipo de documento. Con alguno sin
        // identificar pueden ser dos personas o dos documentos distintos, y cada ítem conserva su tarea.
        var gestiones = hilo.Mensajes
            .SelectMany(m => m.SugerenciasGestion.Where(s => !s.EsRepeticionSinConfirmar).Select(s => (Mensaje: m, Sugerencia: s)))
            .DistinctBy(x => x.Sugerencia is { TrabajadorId: { } trabajador, TipoDocumentoId: { } tipo }
                ? (trabajador, tipo, Guid.Empty)
                : (Guid.Empty, Guid.Empty, x.Sugerencia.Id));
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
        if (hilo.Eventos.Any(e => e.Tipo == TipoEventoConversacion.VisitaCreada)) return;

        var primero = hilo.Mensajes
            .Where(m => !m.EsAutomatico && m.Direccion == DireccionMensaje.Entrante)
            .MinBy(m => m.FechaUtc);
        if (primero is null) return;

        var intencion = await sender.Send(new ObtenerIntencionConversacionQuery(hilo.Id), cancellationToken);
        if (intencion is not { IntencionActual: IntencionCae.CoordinacionAcceso or IntencionCae.UrgenciaAcceso }
            || !(intencion.ConfirmadaPorPersona || intencion.Confianza == ConfianzaIntencion.Alta))
            return;

        // El detalle del hilo solo proyecta las propuestas pendientes y visibles. Una ya resuelta, o sobre un Centro fuera
        // de la cartera, tampoco permite pedir que se anote otra vez; aquí solo se mira si existe, no se enseña nada.
        var mensajeIds = hilo.Mensajes.Select(m => m.Id).ToList();
        if (await comunicacionesContext.SugerenciasVisitaCorreo
                .AnyAsync(s => mensajeIds.Contains(s.MensajeId), cancellationToken))
            return;

        tareas.Add(new TareaPorHacerDto(TipoTareaPorHacer.AnotarVisitaPedida, De(primero)));
    }

    private async Task AnadirVisitasAsync(
        ConversacionDetalleDto hilo, List<TareaPorHacerDto> tareas, Dictionary<Guid, AccesoAlCentro?> accesos,
        CancellationToken cancellationToken)
    {
        var hoy = DiaDeNegocio.Hoy();
        // Un requisito que dos Visitas al mismo Centro exigen con la misma acción es una sola cosa que hacer: se queda la
        // primera en entrar. Otro Centro tiene sus condiciones y su canal, y otra acción es otra tarea.
        var requisitos = new HashSet<(Guid CentroId, Guid Titular, Guid TipoDocumentoId, TipoTareaPorHacer Tipo)>();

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

            var acceso = await AccesoAsync(visita.CentroId, accesos, cancellationToken);
            if (acceso is null
                && !tareas.Any(t => t.Tipo == TipoTareaPorHacer.AveriguarAccesoAlCentro && t.CentroId == visita.CentroId))
                tareas.Add(Tarea(TipoTareaPorHacer.AveriguarAccesoAlCentro));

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
                    if (tipo is null || !requisitos.Add((visita.CentroId, titular, documento.TipoDocumentoId, tipo.Value)))
                        continue;

                    tareas.Add(Tarea(tipo.Value) with
                    {
                        TrabajadorId = trabajador?.TrabajadorId,
                        TrabajadorNombre = trabajador?.NombreCompleto,
                        TipoDocumentoId = documento.TipoDocumentoId,
                        TipoDocumentoNombre = documento.TipoDocumentoNombre,
                        Fecha = documento.VencimientoEnElCentro,
                        Acceso = acceso
                    });
                }
        }
    }

    private async Task AnadirGestionesAsync(
        ConversacionDetalleDto hilo, List<TareaPorHacerDto> tareas, Dictionary<Guid, AccesoAlCentro?> accesos,
        CancellationToken cancellationToken)
    {
        if (hilo.Mensajes.Count == 0) return;

        var mensajeIds = hilo.Mensajes.Select(m => m.Id).ToList();
        var pendientes = new List<GestionListaDto>();
        // Todas las páginas: una Gestión pendiente fuera de la lista se leería como «no queda nada». El listado desempata
        // por Id y todas las páginas se leen de la misma instantánea, así que ninguna fila cae entre dos.
        for (var pagina = 1; ; pagina++)
        {
            var resultado = await sender.Send(new ObtenerGestionesQuery(
                null, EstadoGestion.Pendiente, null, pagina, GestionesPorPagina,
                OrdenarPor: nameof(GestionListaDto.CreadoEnUtc), MensajeOrigenIds: mensajeIds), cancellationToken);
            pendientes.AddRange(resultado.Elementos);
            if (pagina >= resultado.TotalPaginas) break;
        }

        foreach (var gestion in pendientes)
            await AnadirGestionPendienteAsync(gestion, tareas, accesos, cancellationToken);
    }

    private async Task AnadirGestionPendienteAsync(
        GestionListaDto gestion, List<TareaPorHacerDto> tareas, Dictionary<Guid, AccesoAlCentro?> accesos,
        CancellationToken cancellationToken)
    {
        var acceso = await AccesoAsync(gestion.CentroId, accesos, cancellationToken);
        var fuente = new FuenteTareaPorHacer(
            OrigenTareaPorHacer.Gestion, gestion.Id, Dia(gestion.CreadoEnUtc), gestion.CentroNombre);
        // Averiguar cómo se entra solo lo pide una Visita en curso o futura: la Gestión lleva el canal si consta.
        tareas.Add(new TareaPorHacerDto(
            TipoTareaPorHacer.CompletarGestion, fuente, gestion.CentroId, gestion.CentroNombre, gestion.TrabajadorId,
            gestion.TrabajadorNombre, gestion.TipoDocumentoId, gestion.TipoDocumentoNombre, Acceso: acceso));
    }

    // shortcut: solo el canal principal; con varios propósitos por Centro, elegir por el Tipo de documento.
    private async Task<AccesoAlCentro?> AccesoAsync(
        Guid centroId, Dictionary<Guid, AccesoAlCentro?> accesos, CancellationToken cancellationToken)
    {
        if (accesos.TryGetValue(centroId, out var conocido)) return conocido;

        var canal = (await sender.Send(new ObtenerCanalesGestionDeCentroQuery(centroId), cancellationToken))
            .FirstOrDefault(c => c.EsPrincipal);
        // La etiqueta de propósito no es un destino: sin plataforma resuelta ni direcciones, no consta dónde entregar.
        var destino = canal?.Tipo == TipoCanalGestion.Email
            ? canal.EmailsDestinatarios
            : canal?.ProveedorPlataformaCaeNombre;
        return accesos[centroId] = canal is null || string.IsNullOrWhiteSpace(destino)
            ? null
            : new AccesoAlCentro(canal.Tipo, destino, canal.NombreContacto);
    }

    private static FuenteTareaPorHacer De(MensajeDetalleDto mensaje) =>
        new(OrigenTareaPorHacer.Mensaje, mensaje.Id, Dia(mensaje.FechaUtc), mensaje.Remitente);

    private static DateOnly Dia(DateTime utc) => DateOnly.FromDateTime(utc.EnHoraPeninsular());
}
