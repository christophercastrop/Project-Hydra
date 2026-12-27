using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Trabajadores;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Incidencias;
using CaeManager.Domain.Trabajadores;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Incidencias;

/// <summary>
/// Quién alcanza las Incidencias de un Centro eliminado. Eliminar el Centro no borra lo que ocurrió en él: su historial de
/// accidentes e incumplimientos se sigue consultando y gestionando, marcado con «Centro eliminado».
///
/// <para>
/// Solo lo alcanza quien alcanza el Tenant entero (<see cref="IAlcanceDatosService.AlcanzaElTenantEnteroAsync"/>: acceso
/// total o cartera universal). Con una cartera u operación acotada y con el rol Cliente, la lista de Centros visibles sigue
/// trayendo solo los vivos, así que las de un Centro eliminado no se ven: se queda en el lado estrecho a propósito.
/// </para>
/// </summary>
internal static class AlcanceDeIncidencias
{
    /// <summary>
    /// Las tablas de la lectura. Con <paramref name="conCentrosEliminados"/> salta los filtros globales y repone a mano el
    /// Tenant en las dos y el borrado lógico en Incidencias: <c>IgnoreQueryFilters</c> alcanza a la consulta compuesta
    /// entera, así que una tabla que se una a ella después tiene que reponer los suyos. Sin Tenant no devuelve ninguna fila, y
    /// RLS sigue aplicando.
    /// </summary>
    public static (IQueryable<Incidencia> Incidencias, IQueryable<Centro> Centros) Tablas(
        IIncidenciasQueryContext incidencias, ICentrosQueryContext centros, Guid? tenantId, bool conCentrosEliminados) =>
        conCentrosEliminados
            ? (incidencias.Incidencias.IgnoreQueryFilters().Where(i => i.TenantId == tenantId && !i.EstaEliminado),
                centros.Centros.IgnoreQueryFilters().Where(c => c.TenantId == tenantId))
            : (incidencias.Incidencias, centros.Centros);

    /// <summary>
    /// Los Trabajadores que se unen a <see cref="Tablas"/>, con su Tenant y su borrado lógico repuestos en el mismo caso.
    /// </summary>
    public static IQueryable<Trabajador> Trabajadores(
        ITrabajadoresQueryContext trabajadores, Guid? tenantId, bool conCentrosEliminados) =>
        conCentrosEliminados
            ? trabajadores.Trabajadores.IgnoreQueryFilters().Where(t => t.TenantId == tenantId && !t.EstaEliminado)
            : trabajadores.Trabajadores;

    /// <summary>¿Ve quien mira las Incidencias de los Centros eliminados del Tenant?</summary>
    public static async Task<bool> VeIncidenciasDeCentrosEliminadosAsync(
        this IAlcanceDatosService alcance, CancellationToken cancellationToken) =>
        !AmbitoComunicacionesSoloInbound.Activo && await alcance.AlcanzaElTenantEnteroAsync(cancellationToken);

    /// <summary>
    /// ¿Gestiona quien actúa las Incidencias de los Centros eliminados del Tenant? Las mismas que ve, y solo desde el lado de
    /// gestión CAE.
    /// </summary>
    public static async Task<bool> GestionaIncidenciasDeCentrosEliminadosAsync(
        this IAlcanceDatosService alcance, CancellationToken cancellationToken) =>
        await alcance.OperaDesdeElLadoDeGestionAsync(cancellationToken)
        && await alcance.VeIncidenciasDeCentrosEliminadosAsync(cancellationToken);

    /// <summary>
    /// Alcance de gestión sobre la Incidencia de un Centro: el del Centro o, si el Centro está eliminado, el del Tenant entero.
    /// </summary>
    public static async Task<bool> IncidenciaParaGestionVisibleAsync(
        this IAlcanceDatosService alcance, Guid centroId, CancellationToken cancellationToken) =>
        await alcance.CentroParaGestionVisibleAsync(centroId, cancellationToken)
        || await alcance.GestionaIncidenciasDeCentrosEliminadosAsync(cancellationToken);
}
