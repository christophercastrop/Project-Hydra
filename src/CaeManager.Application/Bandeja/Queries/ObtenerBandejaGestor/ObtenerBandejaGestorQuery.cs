using CaeManager.Domain.Common;
using CaeManager.Application.Alertas.Queries.ObtenerAlertas;
using CaeManager.Application.Bandeja.Queries.ObtenerBandejaAgrupada;
using CaeManager.Application.Centros.Queries.ObtenerDocumentacionBloqueantePendiente;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.Queries.ObtenerSugerenciasVisitaCorreoPendientes;
using CaeManager.Application.Configuracion;
using CaeManager.Application.Documentos;
using CaeManager.Application.Documentos.Queries.ObtenerAcreditacionesPorProveedor;
using CaeManager.Application.Documentos.Queries.ObtenerRevisionesIaPendientes;
using CaeManager.Application.Trabajadores.Queries.ObtenerDeteccionesPendientes;
using CaeManager.Application.Visitas;
using CaeManager.Application.Visitas.Queries.ObtenerVisitas;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Trabajadores;
using CaeManager.Domain.Visitas;
using MediatR;
using Microsoft.EntityFrameworkCore;
using CaeManager.Application.Tenants.Encargo;

namespace CaeManager.Application.Bandeja.Queries.ObtenerBandejaGestor;

/// <summary>
/// Fase C: una sola cola priorizada — vencidos, urgentes, faltantes,
/// revisiones IA pendientes y requisitos documentales que bloquean el
/// acceso a un Centro — para que el gestor no tenga que visitar cuatro
/// pantallas distintas para saber qué atender primero. Compone Queries ya
/// existentes vía <see cref="IMediator"/> en vez de reimplementar sus
/// condiciones (mismo patrón que <c>ObtenerDashboardEjecutivoQuery</c>),
/// así que cada alcance/cartera de usuario (<c>IAlcanceDatosService</c>) se
/// sigue resolviendo una única vez, dentro de cada Query compuesta.
///
/// Deliberadamente **no** incluye <see cref="EstadoDocumento.Proximo"/>: es
/// el mismo umbral "todavía no urgente" que ya separa `/alertas` de una
/// cola de trabajo real — ver `EstadoDocumentoUi`. Sigue disponible completo
/// en `/alertas`, que no pierde ninguna fila.
///
/// La cola incluye Visitas confirmadas dentro de la ventana de aviso y sugerencias
/// de Visita urgentes sin resolver. Para incluir una sugerencia, el usuario debe poder
/// ver su conversación de origen (correo o WhatsApp) y cumplir el filtro de cartera de
/// Centros. Las sugerencias urgentes tienen la mayor prioridad después de los bloqueos
/// de acceso (ver <see cref="ObtenerBandejaGestorQueryHandler.Ordenar"/>).
/// </summary>
[AreaDelEncargo("Bandeja")]
public record ObtenerBandejaGestorQuery : IRequest<IReadOnlyList<ItemBandejaDto>>;

public enum TipoItemBandeja
{
    SugerenciaVisitaUrgente,
    Faltante,
    Vencido,
    RequisitoPendiente,
    VisitaUrgente,
    Urgente,
    RevisionIa,
    DeteccionPendiente,
    /// <summary>
    /// La documentación está al día en Talveg pero no se ha subido/actualizado
    /// todavía en la plataforma del cliente (Dokify, Nalanda...) —
    /// <see cref="Documentos.Queries.ObtenerAcreditacionesPorProveedor.ObtenerAcreditacionesPorProveedorQuery"/>,
    /// solo <c>EstadoAcreditacion.PendienteDeSubir</c> (Rechazada es
    /// <see cref="PlataformaRechazada"/>, otra situación: el portal ya la
    /// evaluó y la devolvió, no "falta subirla por primera vez"). Distinto de
    /// Faltante: aquí no hay nada que reclamar a nadie, solo subir un archivo
    /// que Talveg ya tiene.
    /// </summary>
    PlataformaPendiente,
    /// <summary>
    /// La plataforma del cliente evaluó el documento y lo devolvió
    /// (<c>EstadoAcreditacion.Rechazada</c>): hay que corregirlo y volver a
    /// subirlo, con el motivo real del rechazo a la vista. Es trabajo del
    /// Gestor CAE —no una foto del estado que solo se mira en Documentos—, y
    /// pesa más que <see cref="PlataformaPendiente"/>: mientras no se
    /// corrija, la acreditación del documento en esa plataforma es negativa.
    /// </summary>
    PlataformaRechazada,
    /// <summary>
    /// <see cref="EstadoDocumento.Proximo"/> — deliberadamente FUERA de
    /// <see cref="ObtenerBandejaGestorQueryHandler.Fusionar"/> (ver el
    /// comentario de esa clase: es el umbral "todavía no urgente" que separa
    /// <c>/alertas</c> de la cola de trabajo real de Nivel 0). Existe como
    /// valor del enum solo para
    /// <c>ObtenerMiTrabajoAgregadoQueryHandler</c> (Mi trabajo Gen2,
    /// Project-Hydra-Negocio/tecnico/CONTRATO-MI-TRABAJO-GEN2-MULTI-TENANT-2026-09-22.md § 5/D-6: "el
    /// vencimiento próximo entra en Mi trabajo" a nivel agregado, sin
    /// cambiar qué ve <c>/bandeja</c> ni Inicio). <c>Fusionar</c> nunca
    /// produce este valor — /bandeja e Inicio no lo verán jamás.
    /// </summary>
    VencimientoProximo,
    /// <summary>
    /// <see cref="EstadoAcreditacion.Subida"/> — documentación ya
    /// enviada a la plataforma del cliente, a la espera de su respuesta.
    /// Igual que <see cref="VencimientoProximo"/>, deliberadamente fuera de
    /// <c>Fusionar</c> (ver su comentario: "Subida no entra... seguimiento,
    /// no cola") y solo emitido por
    /// <c>ObtenerMiTrabajoAgregadoQueryHandler</c> para el bucket
    /// "Seguimiento" del contrato Gen2 § 5/§ 7.
    /// </summary>
    EnPlataformaSeguimiento,
    /// <summary>
    /// Acreditación <see cref="EstadoAcreditacion.Aceptada"/> cuya vigencia
    /// <b>en la plataforma</b> ya venció: la plataforma del Cliente empresarial
    /// dejó de darla por buena, aunque en TALVEG el documento siga vigente
    /// (decisión P12, 2026-09-23). Es bloqueo de prioridad alta, la misma que
    /// <see cref="Vencido"/>, y la acción va a la acreditación en la plataforma, no al
    /// documento. Igual que <see cref="VencimientoProximo"/>, <c>Fusionar</c>
    /// nunca lo emite: solo
    /// <c>ObtenerMiTrabajoAgregadoQueryHandler.MapearVencidasEnPlataforma</c>.
    /// </summary>
    PlataformaVencida
}

/// <param name="CreadaEnUtc">
/// Cuándo apareció este ítem — solo lo tienen SugerenciaVisitaUrgente/DeteccionPendiente/RevisionIa
/// (Project-Hydra-Negocio/tecnico/docs/blueprints/OPERATIONAL-HOME.md § 6): un documento Vencido/Faltante/Urgente no "aparece",
/// su estado cambia, así que no tiene un momento de creación que registrar. Alimenta el resumen
/// de ausencia — null en el resto de tipos.
/// </param>
/// <param name="ClienteId">
/// Cliente de la situación — agrupador "por situación" del rediseño de
/// Inicio (GrupoCola, hallazgo P-03 de la auditoría de producto
/// 2026-08-16). Resuelto por cada Query de origen (ver AlertaDto,
/// RevisionIaDocumentoDto, DocumentacionBloqueantePendienteDto,
/// VisitaListaDto, SugerenciaVisitaCorreoPendienteDto); null cuando no se
/// pudo resolver un Centro/Cliente para el ítem (queda sin grupo de
/// Cliente — mira <paramref name="EmpresaId"/> antes de darlo por huérfano).
/// </param>
/// <param name="EmpresaNombre">
/// Solo para DeteccionPendiente y revisiones IA de Documento de Empresa: ahí
/// no hay Cliente que resolver, la Empresa ya es el grupo natural (una
/// detección de alta/baja de personal es un hecho de la Empresa, no de un
/// Cliente concreto).
/// </param>
/// <param name="TrabajadorNombre">
/// Solo cuando <paramref name="TrabajadorId"/> referencia un Trabajador real
/// (no una detección sin resolver) — sub-agrupación Empresa→Trabajador de
/// "Requiere atención" (GrupoCola): el nombre visible del segundo nivel, no
/// solo la clave de agrupación.
/// </param>
/// <param name="ProveedorNombre">
/// Solo PlataformaPendiente y PlataformaRechazada — nombre de la plataforma
/// del cliente (Dokify, Nalanda...) a la que falta subir el documento o que
/// lo rechazó. La acción primaria de estos tipos
/// tipo necesita el nombre concreto ("Subir a Dokify"), no un texto genérico
/// como el resto de tipos — ver TipoItemBandejaUi.TextoAccion.
/// </param>
/// <param name="EmpresaEsPropia">
/// Solo cuando el sujeto de la tarea es una Empresa y no una persona
/// (<paramref name="TrabajadorId"/> null, <paramref name="EmpresaId"/> no
/// null, fuera de DeteccionPendiente): true si es la Empresa propia del
/// Tenant propietario, false si es una Subcontrata. Lo rellena solo Mi
/// trabajo Gen2 (<c>ObtenerMiTrabajoAgregadoQueryHandler</c>), que rotula así
/// el sujeto (contrato de Mi trabajo Gen2, § 14). /bandeja no lo rellena: null
/// significa «no se sabe», nunca «Subcontrata».
/// </param>
/// <param name="RechazoBloqueaCentro">
/// Solo PlataformaRechazada y PlataformaVencida: true si el cálculo de estado del Centro de
/// Trabajo (<c>ICalculoEstadoCentroService</c>, D-7 del piloto Outbound)
/// cuenta este documento como causa bloqueante de ESE Centro — la acreditación
/// es aplicable a él (su canal, Trabajador aún asignado, tipo que le aplica).
/// Una no aplicable sigue siendo trabajo en la cola, pero no cierra
/// ningún Centro, y se queda en false. Lo rellena
/// <c>ObtenerBandejaAgrupadaQueryHandler.MarcarRechazosQueBloqueanAsync</c>,
/// al que llaman la cola agrupada que leen /bandeja e Inicio y Mi trabajo
/// agregada (por Tenant propietario, para su severidad «Bloqueo»:
/// <c>ObtenerMiTrabajoAgregadoQueryHandler.EsBloqueo</c>).
/// <see cref="ObtenerBandejaGestorQuery"/> sola no lo rellena: allí
/// false significa «no calculado», no «no bloquea». El orden de la cola
/// (<c>ObtenerBandejaGestorQueryHandler.Ordenar</c>) lee este campo: quien lo
/// rellena tiene que ordenar después de rellenarlo.
/// </param>
/// <param name="AcreditacionId">
/// Solo en los ítems de plataforma (pendiente, rechazada, en seguimiento,
/// vencida en plataforma): la acreditación concreta, para que la acción lleve
/// a su fila en la pestaña Plataforma (<c>?acreditacionId=</c>, P0-9b) y no a
/// la lista entera de todas las plataformas.
/// </param>
/// <param name="VisitaId">Solo en <c>VisitaUrgente</c>: la Visita concreta, para que «Ver visita» abra su ficha (<c>/visitas/{id}</c>) y no la lista entera.</param>
/// <param name="RechazadaEnUtc">
/// Solo PlataformaRechazada: cuándo se anotó en TALVEG el rechazo cuyo motivo va en el subtítulo (ver
/// <c>AcreditacionDrillDownDto.RechazadaEnUtc</c>). No es una fecha límite: <see cref="Ordenar"/> no la lee y no
/// sustituye a <paramref name="Fecha"/>. <c>null</c> si no consta o si quien mira no lee el motivo.
/// </param>
/// <param name="Adelanto">
/// Solo en los vencimientos de un documento: los Centros de Trabajo visibles cuya periodicidad adelanta <paramref name="Fecha"/> y la
/// fecha propia del documento (<see cref="AlertaDto.Adelanto"/>). <c>null</c> si manda la propia.
/// </param>
public record ItemBandejaDto(
    string Id,
    TipoItemBandeja Tipo,
    string Titulo,
    string Subtitulo,
    DateOnly? Fecha,
    Guid? TrabajadorId,
    Guid? CentroId,
    Guid? DocumentoId,
    Guid? TipoDocumentoId,
    Guid? RequisitoId,
    Guid? SugerenciaVisitaId = null,
    Guid? EmpresaId = null,
    DateTime? CreadaEnUtc = null,
    Guid? ClienteId = null,
    string? ClienteNombre = null,
    string? EmpresaNombre = null,
    string? TrabajadorNombre = null,
    string? ProveedorNombre = null,
    bool? EmpresaEsPropia = null,
    bool RechazoBloqueaCentro = false,
    Guid? AcreditacionId = null,
    Guid? VisitaId = null,
    string? CentroNombre = null,
    bool EsPropagacionPendiente = false,
    DateTime? RechazadaEnUtc = null,
    VencimientoAdelantado? Adelanto = null);

public class ObtenerBandejaGestorQueryHandler(
    IMediator mediator, IConfiguracionQueryContext configuracionContext, MemoParametrosSistema? memoParametros = null)
    : IRequestHandler<ObtenerBandejaGestorQuery, IReadOnlyList<ItemBandejaDto>>
{
    public async Task<IReadOnlyList<ItemBandejaDto>> Handle(ObtenerBandejaGestorQuery request, CancellationToken cancellationToken)
    {
        var alertas = await mediator.Send(new ObtenerAlertasQuery(), cancellationToken);
        var revisiones = await mediator.Send(new ObtenerRevisionesIaPendientesQuery(), cancellationToken);
        var requisitos = await mediator.Send(new ObtenerDocumentacionBloqueantePendienteQuery(), cancellationToken);
        var visitasUrgentes = await mediator.Send(new ObtenerVisitasUrgentesQuery(), cancellationToken);
        var sugerenciasVisita = await mediator.Send(new ObtenerSugerenciasVisitaCorreoPendientesQuery(), cancellationToken);
        var detecciones = await mediator.Send(new ObtenerDeteccionesPendientesQuery(), cancellationToken);
        var pendientesPlataforma = await mediator.Send(new ObtenerAcreditacionesPorProveedorQuery(), cancellationToken);

        var parametros = await configuracionContext.LeerParametrosSistemaAsync(memoParametros, cancellationToken);
        var hoy = DiaDeNegocio.Hoy();

        return Fusionar(
            alertas, revisiones, requisitos, visitasUrgentes, sugerenciasVisita, detecciones, pendientesPlataforma,
            hoy, parametros.HorasAvisoVisita, parametros.HorasCriticasVisita);
    }

    /// <summary>
    /// Extraído como método puro y estático (mismo patrón que
    /// <c>ObtenerDashboardEjecutivoQueryHandler.Fusionar</c>) para poder
    /// probar la fusión/prioridad sin tener que construir un
    /// <see cref="IMediator"/> real.
    /// </summary>
    public static IReadOnlyList<ItemBandejaDto> Fusionar(
        IReadOnlyList<AlertaDto> alertas,
        IReadOnlyList<RevisionIaDocumentoDto> revisiones,
        IReadOnlyList<DocumentacionBloqueantePendienteDto> requisitos,
        IReadOnlyList<VisitaListaDto> visitasUrgentes,
        IReadOnlyList<SugerenciaVisitaCorreoPendienteDto> sugerenciasVisita,
        IReadOnlyList<DeteccionPendienteDto> detecciones,
        IReadOnlyList<ProveedorAcreditacionesDto> pendientesPlataforma,
        DateOnly hoy,
        int horasAvisoVisita,
        int horasCriticasVisita)
    {
        var items = new List<ItemBandejaDto>();

        items.AddRange(alertas
            .Where(a => a.Estado != EstadoDocumento.Proximo)
            .Select(a => new ItemBandejaDto(
                Id: a.IdDeFila("alerta"),
                Tipo: a.Estado == EstadoDocumento.Faltante ? TipoItemBandeja.Faltante
                    : a.Estado == EstadoDocumento.Vencido ? TipoItemBandeja.Vencido
                    : TipoItemBandeja.Urgente,
                Titulo: a.TipoDocumentoNombre,
                Subtitulo: a.CentroNombre is null ? a.PropietarioNombre : $"{a.PropietarioNombre} — {a.CentroNombre}",
                Fecha: a.FechaVencimiento,
                TrabajadorId: a.TrabajadorId,
                CentroId: a.CentroId,
                DocumentoId: a.DocumentoId,
                TipoDocumentoId: a.TipoDocumentoId,
                RequisitoId: null,
                ClienteId: a.ClienteId,
                ClienteNombre: a.ClienteNombre,
                EmpresaId: a.EmpresaId,
                EmpresaNombre: a.EmpresaNombre,
                TrabajadorNombre: a.TrabajadorId is null ? null : a.TrabajadorNombre,
                Adelanto: a.Adelanto)));

        items.AddRange(revisiones.Select(r => new ItemBandejaDto(
            Id: IdDeFilaDeCola.Revision(r.Id),
            Tipo: TipoItemBandeja.RevisionIa,
            Titulo: r.TipoDocumentoNombre,
            Subtitulo: $"{r.PropietarioNombre} — {r.Motivo}",
            Fecha: r.FechaEmisionDetectada,
            TrabajadorId: r.TrabajadorId,
            CentroId: null,
            DocumentoId: r.DocumentoId,
            TipoDocumentoId: null,
            RequisitoId: null,
            CreadaEnUtc: r.CreadaEnUtc,
            EmpresaId: r.EmpresaId,
            ClienteId: r.ClienteId,
            ClienteNombre: r.ClienteNombre,
            EmpresaNombre: r.EmpresaNombre,
            // Documento de Trabajador: PropietarioNombre YA es "Nombre
            // Apellidos" (ver ObtenerRevisionesIaPendientesQueryHandler) —
            // Documento de Empresa no tiene Trabajador, se queda sin este dato.
            TrabajadorNombre: r.TrabajadorId is not null ? r.PropietarioNombre : null)));

        // Un bloqueo por documento sin subir o sin validar en la plataforma (decisión 2026-10-10) conserva siempre su fila de
        // requisito, aunque su acreditación PendienteDeSubir salga también en la cola: la fila de requisito es la que cuenta
        // como bloqueo (BloqueaElAcceso, EsBloqueo en Mi trabajo) y la de plataforma solo como actuación. Quitarla convertiría
        // un bloqueo en una actuación y, en un documento de Empresa, N Trabajadores bloqueados en una sola fila sin Trabajador.
        var plataformas = pendientesPlataforma
            .SelectMany(proveedor => proveedor.Clientes.SelectMany(cliente => cliente.Documentos
                .Where(d => d.Estado is EstadoAcreditacion.PendienteDeSubir or EstadoAcreditacion.Rechazada)
                .Select(d => (proveedor, cliente, d))))
            .ToList();
        items.AddRange(requisitos.Select(rq => new ItemBandejaDto(
            Id: IdDeFilaDeCola.Requisito(rq.CentroId, rq.TrabajadorId, rq.EmpresaId, rq.TipoDocumentoId),
            Tipo: TipoItemBandeja.RequisitoPendiente,
            // Un requisito de Empresa bloquea al Trabajador por un documento que NO es suyo: el título lo dice
            // (R2), para que nadie le pida al Trabajador lo que tiene que aportar su Empresa.
            Titulo: rq.Ambito == AmbitoAplicacion.Empresa
                ? $"{rq.TipoDocumentoNombre} (Empresa {rq.EmpresaNombre ?? "sin nombre"})"
                  + (rq.TrabajadorNombre is null ? string.Empty : $" — {rq.TrabajadorNombre}")
                : $"{rq.TipoDocumentoNombre} — {rq.TrabajadorNombre}",
            Subtitulo: rq.CentroNombre,
            Fecha: null,
            TrabajadorId: rq.TrabajadorId,
            CentroId: rq.CentroId,
            DocumentoId: null,
            TipoDocumentoId: rq.TipoDocumentoId,
            RequisitoId: null,
            ClienteId: rq.ClienteId,
            ClienteNombre: rq.ClienteNombre,
            EmpresaId: rq.EmpresaId,
            EmpresaNombre: rq.EmpresaNombre,
            TrabajadorNombre: rq.TrabajadorNombre)));

        items.AddRange(visitasUrgentes
            .Where(GestionesUrgentesDeVisita.EsUrgente)
            .Select(v => new ItemBandejaDto(
                Id: IdDeFilaDeCola.Visita(v.Id),
                Tipo: TipoItemBandeja.VisitaUrgente,
                Titulo: $"Visita {(v.NivelUrgencia == NivelUrgenciaVisita.Critica ? "crítica" : "urgente")}",
                Subtitulo: $"{v.CentroNombre} — {v.ClienteRazonSocial}",
                Fecha: v.FechaInicio,
                TrabajadorId: null,
                CentroId: v.CentroId,
                DocumentoId: null,
                TipoDocumentoId: null,
                RequisitoId: null,
                ClienteId: v.ClienteId,
                ClienteNombre: v.ClienteRazonSocial,
                VisitaId: v.Id)));

        items.AddRange(sugerenciasVisita
            .Where(s => GestionesUrgentesDeVisita.EsUrgente(s, hoy, horasAvisoVisita, horasCriticasVisita))
            .Select(s => new ItemBandejaDto(
                Id: IdDeFilaDeCola.SugerenciaVisita(s.Id),
                Tipo: TipoItemBandeja.SugerenciaVisitaUrgente,
                Titulo: $"Visita sorpresa detectada ({(s.Canal == Domain.Comunicaciones.CanalConversacion.WhatsApp ? "WhatsApp" : "correo")})",
                Subtitulo: s.CentroNombre is null ? s.Resumen : $"{s.CentroNombre} — {s.Resumen}",
                Fecha: s.FechaInicioSugerida,
                TrabajadorId: null,
                CentroId: s.CentroId,
                DocumentoId: null,
                TipoDocumentoId: null,
                RequisitoId: null,
                SugerenciaVisitaId: s.Id,
                CreadaEnUtc: s.CreadaEnUtc,
                ClienteId: s.ClienteId,
                ClienteNombre: s.ClienteNombre)));

        items.AddRange(detecciones.Select(d => new ItemBandejaDto(
            Id: IdDeFilaDeCola.Deteccion(d.Id),
            Tipo: TipoItemBandeja.DeteccionPendiente,
            Titulo: d.Tipo == TipoDeteccion.Nuevo ? "Alta detectada" : "Baja detectada",
            Subtitulo: $"{d.EmpresaRazonSocial} — {d.NombreCompleto}",
            Fecha: null,
            TrabajadorId: null,
            CentroId: null,
            DocumentoId: null,
            TipoDocumentoId: null,
            RequisitoId: null,
            EmpresaId: d.EmpresaId,
            CreadaEnUtc: d.CreadaEnUtc,
            EmpresaNombre: d.EmpresaRazonSocial)));

        // PendienteDeSubir y Rechazada son dos tipos distintos porque piden dos
        // cosas distintas. PendienteDeSubir: la documentación está al día en
        // Talveg y solo falta replicarla en la plataforma del cliente, no hay
        // nada que reclamar. Rechazada: el portal ya la evaluó y la devolvió,
        // hay que corregir y volver a subir, y el motivo real del rechazo es
        // la parte que importa gestionar — por eso va en el subtítulo. Subida
        // no entra: está esperando la respuesta de la plataforma y no hay
        // nada que hacer hasta que llegue (seguimiento, no cola).
        items.AddRange(plataformas.Select(x => new ItemBandejaDto(
            Id: IdDeFilaDeCola.Plataforma(x.d.AcreditacionId),
            Tipo: x.d.Estado == EstadoAcreditacion.Rechazada ? TipoItemBandeja.PlataformaRechazada : TipoItemBandeja.PlataformaPendiente,
            Titulo: x.d.TipoDocumentoNombre,
            Subtitulo: x.d.Estado == EstadoAcreditacion.Rechazada && !string.IsNullOrWhiteSpace(x.d.UltimoMotivoRechazo)
                ? $"{x.d.PropietarioNombre} — {x.d.UltimoMotivoRechazo}"
                : x.d.PropietarioNombre,
            Fecha: null,
            TrabajadorId: x.d.TrabajadorId,
            CentroId: x.d.CentroId,
            DocumentoId: x.d.DocumentoId,
            TipoDocumentoId: x.d.TipoDocumentoId,
            RequisitoId: null,
            ClienteId: x.cliente.ClienteId,
            ClienteNombre: x.cliente.ClienteNombre,
            EmpresaId: x.d.EmpresaId,
            TrabajadorNombre: x.d.TrabajadorId is not null ? x.d.PropietarioNombre : null,
            ProveedorNombre: x.proveedor.ProveedorNombre,
            AcreditacionId: x.d.AcreditacionId,
            CentroNombre: x.d.CentroNombre,
            EsPropagacionPendiente: x.d.Estado == EstadoAcreditacion.PendienteDeSubir,
            RechazadaEnUtc: x.d.RechazadaEnUtc)));

        // Aquí todavía no se sabe qué Rechazada cierra su Centro de Trabajo
        // (RechazoBloqueaCentro sin calcular): este orden vale para la cola
        // plana. La cola agrupada y Mi trabajo agregada marcan los rechazos y
        // vuelven a ordenar con la misma regla.
        return Ordenar(items);
    }

    /// <summary>
    /// Orden único de la cola (decisiones 9 y 10 del propietario, 2026-10-03):
    /// primero todo lo que bloquea el acceso
    /// (<see cref="ObtenerBandejaAgrupadaQueryHandler.BloqueaElAcceso"/>: un
    /// requisito bloqueante pendiente o una Rechazada que cierra su Centro de
    /// Trabajo), después el resto. El bloqueo tiene precedencia sobre la
    /// severidad documental y sobre cualquier otro tipo, también sobre una
    /// sugerencia de visita o una Visita urgentes. Dentro de cada tramo:
    /// <see cref="Prioridad"/> del tipo, luego fecha, luego Id.
    ///
    /// <para>
    /// Lee <see cref="ItemBandejaDto.RechazoBloqueaCentro"/>, que sin calcular
    /// vale false: una Rechazada sin marcar se ordena como no bloqueante. Por eso
    /// quien marca los rechazos (la cola agrupada y Mi trabajo agregada) ordena
    /// DESPUÉS de marcarlos. Público para que las dos lo hagan con esta regla y
    /// no con una copia; Mi trabajo agregada añade además tipos que
    /// <see cref="Fusionar"/> no emite (<see cref="TipoItemBandeja.PlataformaVencida"/>).
    /// </para>
    /// </summary>
    public static List<ItemBandejaDto> Ordenar(IEnumerable<ItemBandejaDto> items) => items
        .OrderBy(i => ObtenerBandejaAgrupadaQueryHandler.BloqueaElAcceso(i) ? 0 : 1)
        .ThenBy(i => Prioridad(i.Tipo))
        .ThenBy(i => i.Fecha)
        .ThenBy(i => i.Id)
        .ToList();

    /// <summary>
    /// Prioridad de cada tipo dentro de su tramo (menor, antes). Única fuente:
    /// la usan <see cref="Ordenar"/> y el orden de grupos de la cola agrupada.
    /// Vencido va antes que Faltante (decisión 10 del propietario, 2026-10-03),
    /// y una acreditación vencida en la plataforma pesa lo mismo que un
    /// documento vencido en TALVEG (D-6: «Vencida → alta»). Entre lo que no
    /// bloquea, una sugerencia de visita sin confirmar va la primera (sin
    /// confirmarla no hay ni Visita ni documentación que verificar), y una
    /// Visita confirmada dentro de la ventana pesa más que un documento Urgente
    /// individual o una revisión IA. La precedencia de lo que bloquea el acceso
    /// no está aquí, sino en <see cref="Ordenar"/>: depende del ítem, no solo
    /// de su tipo.
    /// </summary>
    public static int Prioridad(TipoItemBandeja tipo) => tipo switch
    {
        TipoItemBandeja.SugerenciaVisitaUrgente => 0,
        TipoItemBandeja.Vencido => 1,
        TipoItemBandeja.PlataformaVencida => 1,
        TipoItemBandeja.Faltante => 2,
        TipoItemBandeja.PlataformaRechazada => 3,
        TipoItemBandeja.VisitaUrgente => 4,
        TipoItemBandeja.RequisitoPendiente => 5,
        TipoItemBandeja.Urgente => 6,
        _ => 7
    };
}
