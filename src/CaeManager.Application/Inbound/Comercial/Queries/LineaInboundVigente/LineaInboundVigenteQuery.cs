using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Comercial;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;

/// <summary>
/// ¿Tiene el Tenant activo, como Tenant beneficiario, un Producto Contratado de la línea Inbound vigente? Por defecto
/// solo consulta el plano comercial. Decide si la interfaz enseña la sección «Inbound» (menú lateral y destinos de la paleta) y, con
/// el mismo criterio (<see cref="LineaInboundVigenteQueryHandler.TieneLineaVigenteAsync"/>), si un
/// <see cref="IComandoInbound"/> pasa la puerta del pipeline (<see cref="PuertaLineaInboundBehavior{TRequest,TResponse}"/>,
/// ADR-013 N-5). Nunca sustituye a la autoridad de una Query o un Command de Inbound, que sigue siendo su capacidad, ni al
/// gate de la lectura entre Tenants, que lo impone la base (DN-7, <c>app_inbound_tenant_contratista_del_contrato</c>). Los
/// actos de gobierno de la configuración de Inbound del Tenant TCE (IN-40b, <c>Inbound.ConfiguracionTenant</c>) la exigen
/// además de <c>GobernarInbound</c>, como condición y no como permiso: el Administrador de un Tenant TEC en su propio
/// Tenant también tiene esa capacidad, y es la línea vigente la que lo deja fuera. Quitarla del handler de la Query abre
/// la configuración a él; en el Command la repite la puerta del pipeline.
///
/// <para>
/// El criterio es exactamente el de ese gate de la base: línea <see cref="LineaProductoContratado.Inbound"/>, estado
/// <see cref="EstadoProductoContratado.Vigente"/>, no eliminado y con el inicio de la vigencia ya alcanzado. Cuenta el
/// Tenant beneficiario (el <c>TenantId</c> del Producto Contratado), nunca el Pagador TALVEG. Un Producto Contratado dado
/// de baja o corregido queda <see cref="EstadoProductoContratado.Finalizado"/> y no cuenta; no hay otro estado (el cobro
/// vive en <c>Tenant.EstadoComercial</c> y no entra aquí). La diferencia con la base es el reloj: aquí el de la aplicación,
/// allí <c>clock_timestamp()</c>; un desfase solo adelanta o retrasa unos segundos que la sección aparezca.
/// </para>
///
/// <para>
/// Falla cerrado: sin Tenant activo responde <c>false</c>. El filtro por el Tenant activo y por las filas no eliminadas
/// se escribe aquí aunque lo repitan el filtro global de la entidad y la política <c>aislamiento_tenant</c>, para que la
/// respuesta no dependa de que el contexto de lectura los aplique.
/// </para>
/// </summary>
[AreaDelEncargo("Comercial")]
public record LineaInboundVigenteQuery : IRequest<bool>
{
    /// <summary>Para ofrecer la gestión se exige GestionarInbound antes de consultar la línea comercial.</summary>
    public bool ExigirGestion { get; init; }
}

public class LineaInboundVigenteQueryHandler(ILineaInboundQueryContext contexto, ITenantActual tenantActual, TimeProvider reloj,
    IAutorizacionInbound? autorizacion = null)
    : IRequestHandler<LineaInboundVigenteQuery, bool>
{
    public async Task<bool> Handle(LineaInboundVigenteQuery request, CancellationToken cancellationToken)
    {
        if (request.ExigirGestion && (autorizacion is null
            || !await autorizacion.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken)))
            return false;

        if (tenantActual.TenantId is not { } tenantId)
            return false;

        return await TieneLineaVigenteAsync(contexto, tenantId, reloj.GetUtcNow().UtcDateTime, cancellationToken);
    }

    /// <summary>
    /// El criterio de la línea vigente para <paramref name="tenantId"/> en el instante <paramref name="ahoraUtc"/>. Lo comparte
    /// la puerta del pipeline (<see cref="PuertaLineaInboundBehavior{TRequest,TResponse}"/>, N-5) para no copiarlo.
    /// </summary>
    public static Task<bool> TieneLineaVigenteAsync(
        ILineaInboundQueryContext contexto, Guid tenantId, DateTime ahoraUtc, CancellationToken cancellationToken) =>
        contexto.ProductosContratados.AnyAsync(p =>
                p.TenantId == tenantId
                && p.Linea == LineaProductoContratado.Inbound
                && p.Estado == EstadoProductoContratado.Vigente
                && !p.EstaEliminado
                && p.VigenteDesdeUtc <= ahoraUtc,
            cancellationToken);
}
