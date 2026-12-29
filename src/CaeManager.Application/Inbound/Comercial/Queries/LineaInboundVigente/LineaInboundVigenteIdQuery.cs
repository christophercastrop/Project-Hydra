using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Comercial.Commands.DarDeBajaLineaInbound;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Comercial;
using CaeManager.Domain.Common;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;

/// <summary>
/// El identificador de la línea Inbound vigente del Tenant de la Sesión Privilegiada de Aprovisionamiento, para que la baja
/// y la corrección actúen sobre la que había al abrirlas. Misma autoridad y mismos errores que esos comandos. El estado
/// es el de la finalización (<c>FinalizarInboundVigenteAsync</c>), sin mirar el inicio de la vigencia.
/// </summary>
[AreaDelEncargo("Comercial")]
public record LineaInboundVigenteIdQuery : IRequest<Result<Guid>>;

public class LineaInboundVigenteIdQueryHandler(
    ILineaInboundQueryContext contexto, ITenantActual tenantActual, ISesionPrivilegiadaActual sesionPrivilegiadaActual)
    : IRequestHandler<LineaInboundVigenteIdQuery, Result<Guid>>
{
    public async Task<Result<Guid>> Handle(LineaInboundVigenteIdQuery request, CancellationToken cancellationToken)
    {
        // Esta lectura no pasa por la elevación de escritura. Revalidamos antes de que la autoridad común
        // consulte la sesión memorizada del circuito, que puede haber sido cerrada en otra pestaña.
        if (tenantActual.TenantId is null
            || await sesionPrivilegiadaActual.RevalidarAsync(cancellationToken) is null
            || await AutoridadSobreLaLineaInbound.TenantAutorizadoAsync(tenantActual, sesionPrivilegiadaActual, cancellationToken)
                is not { } tenantId)
            return Result.Fallo<Guid>(ErroresDarDeBajaLineaInbound.NoAutorizado);

        var id = await contexto.ProductosContratados
            .Where(p => p.TenantId == tenantId
                        && p.Linea == LineaProductoContratado.Inbound
                        && p.Estado == EstadoProductoContratado.Vigente
                        && !p.EstaEliminado)
            .Select(p => (Guid?)p.Id)
            .SingleOrDefaultAsync(cancellationToken);

        return id is { } vigente ? Result.Exito(vigente) : Result.Fallo<Guid>(ErroresDarDeBajaLineaInbound.SinLineaVigente);
    }
}
