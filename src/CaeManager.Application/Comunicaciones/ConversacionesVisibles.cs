using CaeManager.Application.Common;
using CaeManager.Application.Integraciones;
using CaeManager.Domain.Comunicaciones;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Comunicaciones;

/// <summary>
/// Las conversaciones que un listado puede mostrar, con la misma regla que la acción que abre cada una
/// (<see cref="AlcanceDatosServiceExtensions.ConversacionVisibleAsync"/>, y con ella
/// <see cref="AlcanceDeMensajesDeConversacion.MensajeVisibleAsync"/>), traducida a SQL (D-6 b, R-3a). La usa la bandeja de
/// Comunicaciones (<c>ObtenerConversacionesQuery</c>), para que el listado no muestre lo que la acción rechaza ni al revés.
/// Mi trabajo y la Bandeja del Gestor CAE aplican el filtro por lotes a las sugerencias de Visita junto al filtro de Centros.
/// El prellenado comprueba la conversación de origen con <c>ConversacionVisibleAsync</c>. La regla de conversación tiene dos partes:
/// <list type="number">
/// <item>La regla por anclas de <see cref="VisibilidadConversacion"/> (<see cref="VisibilidadConversacion.Predicado{T}"/>),
/// la misma expresión que el detalle evalúa en memoria: cartera del Cliente empresarial, alcance de gestión de la Empresa
/// contraparte y, sin ancla, triaje o buzón personal propio.</item>
/// <item>La regla del buzón de <see cref="IAlcanceDatosService.ConexionIntegracionVisibleAsync"/>: fuera los hilos de un
/// buzón personal de otro Gestor CAE y los de una conexión eliminada, con la que el detalle falla cerrado. Las conexiones
/// se leen en una sentencia aparte con <c>IgnoreQueryFilters</c>, para ver también las eliminadas, y el Tenant se filtra a
/// mano (el filtro global combina Tenant y borrado lógico, e ignorarlo quita los dos); RLS sigue aplicando. No va dentro
/// de la consulta compuesta, porque ahí <c>IgnoreQueryFilters</c> quitaría también el filtro de Tenant de las
/// conversaciones. La lista de excluidas solo puede estrechar.</item>
/// </list>
/// Queda una diferencia, anterior a R-3a: una conversación cuya <c>ConexionIntegracionId</c> no existe (la columna no
/// tiene clave foránea) sigue en la Bandeja de entrada. El detalle y las sugerencias de Visita exigen que exista la conexión.
/// </summary>
public static class ConversacionesVisibles
{
    public delegate Task<IQueryable<Conversacion>> FiltroDeSugerencias(
        IQueryable<Conversacion> conversaciones, IAlcanceDatosService? alcanceDeSesion, CancellationToken cancellationToken);

    /// <summary>
    /// Las sugerencias de Visita solo admiten hilos sin conexión asociada o con una conexión visible que exista.
    /// Sin sesión, el cálculo de fondo conserva los buzones de uso compartido del Tenant y excluye todos los personales.
    /// </summary>
    public static FiltroDeSugerencias ParaSugerencias(
        ICurrentUserService usuarioActual, IIntegracionesQueryContext integracionesContext, ITenantActual tenantActual) =>
        (conversaciones, alcanceDeSesion, cancellationToken) => FiltrarAsync(
            conversaciones, alcanceDeSesion, usuarioActual, integracionesContext, tenantActual,
            exigirConexionExistente: true, cancellationToken);

    public static Task<IQueryable<Conversacion>> FiltrarAsync(
        IQueryable<Conversacion> conversaciones,
        IAlcanceDatosService alcanceDatos,
        ICurrentUserService currentUserService,
        IIntegracionesQueryContext integracionesContext,
        ITenantActual tenantActual,
        CancellationToken cancellationToken) => FiltrarAsync(
            conversaciones, alcanceDatos, currentUserService, integracionesContext, tenantActual,
            exigirConexionExistente: false, cancellationToken);

    private static async Task<IQueryable<Conversacion>> FiltrarAsync(
        IQueryable<Conversacion> conversaciones,
        IAlcanceDatosService? alcanceDatos,
        ICurrentUserService currentUserService,
        IIntegracionesQueryContext integracionesContext,
        ITenantActual tenantActual,
        bool exigirConexionExistente,
        CancellationToken cancellationToken)
    {
        if (alcanceDatos is not null)
        {
            var visibilidad = await VisibilidadConversacion.ResolverAsync(alcanceDatos, cancellationToken);
            conversaciones = conversaciones.Where(visibilidad.Predicado<Conversacion>(
                c => c.ClienteId, c => c.EmpresaId, c => c.ConexionIntegracionId));
        }

        if (exigirConexionExistente)
        {
            var usuarioActualId = alcanceDatos is null ? null : await currentUserService.ObtenerUsuarioActualIdAsync();
            var permitidas = await integracionesContext.ConexionesIntegracion
                .Where(c => c.GestorPropietarioId == null || c.GestorPropietarioId == usuarioActualId)
                .Select(c => c.Id)
                .ToListAsync(cancellationToken);
            return conversaciones.Where(c => c.ConexionIntegracionId == null || permitidas.Contains(c.ConexionIntegracionId!.Value));
        }

        var excluidas = await ConexionesExcluidasAsync(currentUserService, integracionesContext, tenantActual, cancellationToken);
        return excluidas.Count == 0
            ? conversaciones
            : conversaciones.Where(c => c.ConexionIntegracionId == null || !excluidas.Contains(c.ConexionIntegracionId!.Value));
    }

    /// <summary>
    /// Las conexiones del Tenant actual cuyos hilos no se muestran: las eliminadas y los buzones personales de otro Gestor
    /// CAE (<c>GestorPropietarioId</c> distinto del usuario de la sesión; sin usuario, todos los personales). Sin Tenant
    /// actual no hay filas de Tenant que leer, y se usa la consulta con filtros, como antes.
    /// </summary>
    private static async Task<List<Guid>> ConexionesExcluidasAsync(
        ICurrentUserService currentUserService, IIntegracionesQueryContext integracionesContext, ITenantActual tenantActual,
        CancellationToken cancellationToken)
    {
        var usuarioActualId = await currentUserService.ObtenerUsuarioActualIdAsync();

        if (tenantActual.TenantId is not { } tenant)
            return await integracionesContext.ConexionesIntegracion
                .Where(c => c.GestorPropietarioId != null && c.GestorPropietarioId != usuarioActualId)
                .Select(c => c.Id)
                .ToListAsync(cancellationToken);

        return await integracionesContext.ConexionesIntegracion
            .IgnoreQueryFilters()
            .Where(c => c.TenantId == tenant
                        && (c.EstaEliminado || (c.GestorPropietarioId != null && c.GestorPropietarioId != usuarioActualId)))
            .Select(c => c.Id)
            .ToListAsync(cancellationToken);
    }
}
