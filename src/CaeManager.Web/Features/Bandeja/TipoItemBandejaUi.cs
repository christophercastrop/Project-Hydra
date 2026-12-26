using CaeManager.Application.Bandeja.Queries.ObtenerBandejaAgrupada;
using CaeManager.Application.Bandeja.Queries.ObtenerBandejaGestor;
using CaeManager.Application.Reclamaciones;
using CaeManager.Domain.Common;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Bandeja.Recursos;

namespace CaeManager.Web.Features.Bandeja;

/// <summary>
/// Traduce TipoItemBandeja a color/etiqueta/texto de la acción primaria —
/// mismo espíritu que EstadoDocumentoUi, un solo sitio de traducción.
/// </summary>
public static class TipoItemBandejaUi
{
    /// <summary>
    /// Recibe el ítem completo, no solo el tipo. Un RequisitoPendiente es un Trabajador bloqueado en un Centro
    /// (también el recién dado de alta sin documentación: ya no hay excepción de «alta nueva») o, sin Trabajador, un
    /// documento bloqueante de Empresa con solo voluntarios inactivos en el Centro; en los dos casos, rojo.
    /// </summary>
    public static TonoBadge Tono(ItemBandejaDto item) => item.Tipo switch
    {
        TipoItemBandeja.SugerenciaVisitaUrgente => TonoBadge.Peligro,
        TipoItemBandeja.Faltante => TonoBadge.Peligro,
        TipoItemBandeja.Vencido => TonoBadge.Peligro,
        // Mismo tono que EstadoAcreditacion.Rechazada en PlataformaTab.razor.
        TipoItemBandeja.PlataformaRechazada => TonoBadge.Peligro,
        // La plataforma ya no la da por buena (P12): mismo rojo que Vencido.
        TipoItemBandeja.PlataformaVencida => TonoBadge.Peligro,
        TipoItemBandeja.RequisitoPendiente => TonoBadge.Peligro,
        TipoItemBandeja.VisitaUrgente => TonoBadge.Advertencia,
        TipoItemBandeja.Urgente => TonoBadge.Advertencia,
        TipoItemBandeja.RevisionIa => TonoBadge.Advertencia,
        TipoItemBandeja.DeteccionPendiente => TonoBadge.Advertencia,
        // Mismo tono que ya usa PlataformaTab.razor para EstadoAcreditacion.PendienteDeSubir.
        TipoItemBandeja.PlataformaPendiente => TonoBadge.Advertencia,
        // Próximo/Seguimiento (solo Mi trabajo Gen2, Nivel 0 nunca los emite):
        // ninguno de los dos es una acción vencida ni bloqueante, son el
        // horizonte que el Gestor CAE vigila — mismo tono neutro que el resto
        // de estados informativos sin acción pendiente.
        TipoItemBandeja.VencimientoProximo => TonoBadge.Neutro,
        TipoItemBandeja.EnPlataformaSeguimiento => TonoBadge.Neutro,
        _ => TonoBadge.Neutro
    };

    /// <summary>
    /// Clase de un pendiente para los recuentos de un grupo de la cola (GrupoCola): su orden y la clave de su rótulo en
    /// TextosMiTrabajo (en singular y en plural). «vencido» es solo lo que venció en TALVEG, lo mismo que
    /// cuentan Inicio y Alertas; lo que la plataforma CAE da por vencido se rotula aparte («vencido en la plataforma»)
    /// porque ni Inicio ni Alertas lo cuentan como vencido. Un documento que nunca se aportó es «faltante», el mismo nombre
    /// que su grupo en Alertas, y un Trabajador sin acceso a un Centro es un «bloqueo de acceso».
    /// </summary>
    public static (int Orden, string ClaveUno, string ClaveVarios) ClaseDeRecuento(TipoItemBandeja tipo) => tipo switch
    {
        TipoItemBandeja.Vencido => (0, "RecuentoVencidoUno", "RecuentoVencidoVarios"),
        TipoItemBandeja.Faltante => (1, "RecuentoFaltanteUno", "RecuentoFaltanteVarios"),
        TipoItemBandeja.RequisitoPendiente => (2, "RecuentoBloqueoUno", "RecuentoBloqueoVarios"),
        TipoItemBandeja.PlataformaVencida => (3, "RecuentoVencidoEnPlataformaUno", "RecuentoVencidoEnPlataformaVarios"),
        TipoItemBandeja.PlataformaRechazada => (4, "RecuentoRechazadoUno", "RecuentoRechazadoVarios"),
        TipoItemBandeja.SugerenciaVisitaUrgente or TipoItemBandeja.VisitaUrgente => (5, "RecuentoVisitaUno", "RecuentoVisitaVarios"),
        TipoItemBandeja.Urgente or TipoItemBandeja.VencimientoProximo => (6, "RecuentoPorVencerUno", "RecuentoPorVencerVarios"),
        _ => (7, "RecuentoPendienteUno", "RecuentoPendienteVarios")
    };

    /// <summary>Icono de la caja de 26 px de la fila de Mi trabajo (maqueta): uno por familia de tarea.</summary>
    public static string Icono(ItemBandejaDto item) => item.Tipo switch
    {
        TipoItemBandeja.SugerenciaVisitaUrgente or TipoItemBandeja.VisitaUrgente => "visitas",
        TipoItemBandeja.RevisionIa or TipoItemBandeja.DeteccionPendiente => "ia",
        TipoItemBandeja.PlataformaPendiente or TipoItemBandeja.PlataformaRechazada or TipoItemBandeja.PlataformaVencida
            or TipoItemBandeja.EnPlataformaSeguimiento => "plataforma",
        TipoItemBandeja.Vencido or TipoItemBandeja.VencimientoProximo => "reloj",
        TipoItemBandeja.Urgente => "advertencia",
        _ => "documentos"
    };

    public static string Texto(ItemBandejaDto item) => item.Tipo switch
    {
        TipoItemBandeja.SugerenciaVisitaUrgente => "Visita sorpresa",
        TipoItemBandeja.Faltante => "Pendiente",
        TipoItemBandeja.Vencido => "Vencido",
        // «Bloqueado» es un estado del Trabajador, no del Centro: la fila es un Trabajador sin acceso a ESE Centro.
        TipoItemBandeja.RequisitoPendiente => item.TrabajadorId is null
            ? TextosMiTrabajo.Texto("TipoRequisitoDeEmpresa")
            : "Trabajador bloqueado",
        TipoItemBandeja.VisitaUrgente => "Visita próxima",
        TipoItemBandeja.Urgente => "Por vencer",
        TipoItemBandeja.RevisionIa => "Revisión IA",
        TipoItemBandeja.DeteccionPendiente => "Detección de personal",
        // No "Falta": la documentación existe y está al día en Talveg, solo
        // falta replicarla en la plataforma del cliente — un badge "Falta"
        // sugeriría (incorrectamente) que hay que reclamarla a alguien.
        TipoItemBandeja.PlataformaPendiente => "Pendiente de envío",
        // La plataforma ya evaluó el documento y lo devolvió: no es «falta»
        // ni «pendiente», es una respuesta negativa que hay que atender.
        TipoItemBandeja.PlataformaRechazada => "Rechazada por plataforma",
        TipoItemBandeja.VencimientoProximo => TextosMiTrabajo.Texto("TipoProximo"),
        TipoItemBandeja.EnPlataformaSeguimiento => TextosMiTrabajo.Texto("TipoEnPlataforma"),
        TipoItemBandeja.PlataformaVencida => TextosMiTrabajo.Texto("TipoVencidaEnPlataforma"),
        _ => "—"
    };

    /// <summary>
    /// Recibe el ítem completo, no solo el tipo — PlataformaPendiente necesita
    /// el nombre real de la plataforma ("Subir a Dokify"), que es un dato del
    /// ítem (ItemBandejaDto.ProveedorNombre), no un texto fijo por tipo como
    /// el resto de acciones.
    /// </summary>
    public static string TextoAccion(ItemBandejaDto item) => item.Tipo switch
    {
        TipoItemBandeja.Faltante => "Subir documento",
        TipoItemBandeja.RevisionIa => "Revisar",
        TipoItemBandeja.RequisitoPendiente => "Ver requisito",
        TipoItemBandeja.SugerenciaVisitaUrgente => "Confirmar visita",
        TipoItemBandeja.VisitaUrgente => "Ver visita",
        TipoItemBandeja.DeteccionPendiente => "Revisar detección",
        TipoItemBandeja.PlataformaPendiente => $"Subir a {item.ProveedorNombre}",
        TipoItemBandeja.PlataformaRechazada => $"Corregir en {item.ProveedorNombre}",
        TipoItemBandeja.VencimientoProximo => TextosMiTrabajo.Texto("AccionVerDocumento"),
        TipoItemBandeja.EnPlataformaSeguimiento => TextosMiTrabajo.Formato("AccionVerEnPlataforma", item.ProveedorNombre ?? string.Empty),
        TipoItemBandeja.PlataformaVencida => TextosMiTrabajo.Formato("AccionRenovarEnPlataforma", item.ProveedorNombre ?? string.Empty),
        _ => "Gestionar"
    };

    /// <summary>
    /// U-2 (plan de sesiones nocturnas 2026-09-02): Bandeja hoy "solo navega"
    /// (AccionesBandeja), a diferencia de Centro 360/Trabajador 360/Documentos,
    /// que sí ofrecen reclamar — este es el gate que decide cuándo tiene
    /// sentido el botón "Reclamar" en un ítem. Solo Faltante/Vencido/Urgente
    /// son documentos de Trabajador reclamables por email hoy (ver
    /// ObtenerLoteReclamacionQuery); el resto de tipos (RevisionIa,
    /// RequisitoPendiente, visitas, detecciones, PlataformaPendiente) no son
    /// "algo que se le pide a alguien por correo", son otra clase de trabajo.
    /// Si la fecha la adelanta un Centro, el envío sigue mirando la propia del documento
    /// (<see cref="VentanaReclamacion"/>): fuera de esa ventana no se ofrece lo que dejaría fuera.
    /// </summary>
    public static bool EsReclamable(ItemBandejaDto item) =>
        item.Tipo is TipoItemBandeja.Faltante or TipoItemBandeja.Vencido or TipoItemBandeja.Urgente
        && item.TrabajadorId is not null
        && item.TipoDocumentoId is not null
        && (item.Adelanto is null || VentanaReclamacion.EsReclamable(item.Adelanto.FechaDelDocumento, DiaDeNegocio.Hoy()));

    /// <summary>
    /// «Bloquea acceso» solo cuando de verdad bloquea.
    /// <see cref="GrupoColaDto.BloqueaAcceso"/> es la clave de orden del grupo.
    /// Qué item bloquea de verdad —requisito pendiente (Trabajador bloqueado en un
    /// Centro), o acreditación Rechazada que el cálculo del Centro cuenta como
    /// bloqueante (D-7)— lo decide
    /// <see cref="ObtenerBandejaAgrupadaQueryHandler.BloqueaElAcceso"/>,
    /// no esta clase.
    ///
    /// <para>
    /// Vive aquí, y no en <c>GrupoCola</c>, porque tiene ya dos lectores que no
    /// pueden divergir: la tarjeta del grupo (badge y banda, en «Mi trabajo» y
    /// en Inicio) y el recuento «N grupos · M bloquean acceso» de la cabecera
    /// de «Requiere atención» en Inicio. Un grupo marcado en la tarjeta y no
    /// contado arriba —o al revés— sería peor que no decir nada.
    /// </para>
    /// </summary>
    public static bool BloqueaAccesoDeVerdad(GrupoColaDto grupo) =>
        grupo.BloqueaAcceso
        && grupo.Items.Any(ObtenerBandejaAgrupadaQueryHandler.BloqueaElAcceso);

    /// <summary>
    /// Gate del hallazgo de P9 (2026-09-18, Project-Hydra-Negocio/tecnico/CAPA-USUARIO-AVANZADO-TALVEG.md
    /// § 6.1 quinquies): «solo la vigencia es copiable», con la excepción
    /// acotada de Detección/Revisión IA para la fecha del suceso. Antes de
    /// este gate, <c>PanelResolverItem</c> envolvía <c>Item.Fecha</c> en
    /// <c>TextoFechaCopiable</c> para TODOS los tipos sin mirar cuál era, y el
    /// hallazgo documentó el defecto sin corregirlo.
    ///
    /// <para>
    /// <b>Medido contra <see cref="ObtenerBandejaGestorQueryHandler"/>
    /// (2026-09-18), no asumido de la redacción del hallazgo</b> — que decía
    /// "todos los tipos salvo RevisionIa/DeteccionPendiente" sin comprobar qué
    /// representa <c>Fecha</c> en cada uno. La comprobación real:
    /// </para>
    /// <list type="bullet">
    ///   <item><description><c>Faltante</c>/<c>Vencido</c>/<c>Urgente</c>: <c>Fecha = FechaVencimiento</c> — ES vigencia, copiable bajo la regla estricta sin necesitar la excepción de P9.</description></item>
    ///   <item><description><c>RevisionIa</c>: <c>Fecha = FechaEmisionDetectada</c> — la excepción de P9.</description></item>
    ///   <item><description><c>VisitaUrgente</c>: <c>Fecha = FechaInicio</c> — NI vigencia NI P9. El defecto real.</description></item>
    ///   <item><description><c>SugerenciaVisitaUrgente</c>: <c>Fecha = FechaInicioSugerida</c> — NI vigencia NI P9. El defecto real.</description></item>
    ///   <item><description><c>RequisitoPendiente</c>/<c>DeteccionPendiente</c>/<c>PlataformaPendiente</c>/<c>PlataformaRechazada</c>: <c>Fecha = null</c> hoy — sin fecha no hay nada que copiar, el propio componente ya lo trata como texto plano.</description></item>
    /// </list>
    /// <para>
    /// Restringir a solo RevisionIa/DeteccionPendiente, como decía la
    /// redacción literal del hallazgo, habría sido un cambio de más: le habría
    /// quitado la copia de vigencia a Faltante/Vencido/Urgente, que es
    /// legítima. El gate excluye únicamente los dos tipos donde <c>Fecha</c>
    /// no es ni vigencia ni la excepción.
    /// </para>
    /// </summary>
    public static bool EsFechaCopiable(ItemBandejaDto item) =>
        item.Tipo is not (TipoItemBandeja.VisitaUrgente or TipoItemBandeja.SugerenciaVisitaUrgente);
}
