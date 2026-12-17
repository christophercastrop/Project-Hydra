using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.CoordinacionPreventiva;
using MediatR;

namespace CaeManager.Application.Inbound.AccesoFisico.Presentes;

[AreaDelEncargo("ContratosAcceso")]
public sealed record ObtenerReglaDocumentalPermisoQuery(Guid CentroId, Guid ActividadId, TipoPermisoTrabajo Tipo)
    : IRequest<ReglaDocumentalPermisoDto?>;

public sealed record ReglaDocumentalPermisoDto(Guid? RevisionId, SimulacionDocumentalPermiso Seleccion);

public sealed class ObtenerReglaDocumentalPermisoQueryHandler(ILectorPlanificacionCentro plan,
    ILectorMatrizConcurrencia matrices, IAlcanceDatosService alcance, IAutorizacionInbound autorizacion,
    ISender mediador, IInvalidadorAlcance invalidador, ITenantActual tenant, ICurrentUserService usuario)
    : IRequestHandler<ObtenerReglaDocumentalPermisoQuery, ReglaDocumentalPermisoDto?>
{
    public async Task<ReglaDocumentalPermisoDto?> Handle(ObtenerReglaDocumentalPermisoQuery request, CancellationToken ct)
    {
        if (!await autorizacion.TieneAsync(CapacidadInbound.GestionarInbound, ct)
            || request.CentroId == Guid.Empty || request.ActividadId == Guid.Empty || !Enum.IsDefined(request.Tipo)
            || tenant.TenantId is not { } propietario || propietario == Guid.Empty
            || await usuario.ObtenerUsuarioActualIdAsync() is not { } actor || actor == Guid.Empty)
            return null;

        var centro = request.CentroId;
        invalidador.Invalidar();
        if (await matrices.ClienteEmpresarialAsync(centro, ct) is not { } empresa || !await PermitidoAsync(empresa))
            return null;
        var regla = (await plan.ReglasActualesAsync(centro, [request.ActividadId], ct)).SingleOrDefault(r => r.Tipo == request.Tipo);
        if (regla is not null && (regla.TenantId != propietario || regla.CentroId != centro || regla.ActividadId != request.ActividadId))
            return null;
        // Aun retirada la Actividad se permite recuperar la versión para limpiar la selección.
        if (regla is null && !await matrices.TodasActivasAsync([request.ActividadId], ct))
            return null;
        invalidador.Invalidar();
        if (await matrices.ClienteEmpresarialAsync(centro, ct) != empresa || !await PermitidoAsync(empresa))
            return null;
        return new(regla?.Id, regla is null ? new(request.ActividadId, request.Tipo, [], [])
            : SimulacionDocumentalPermiso.Desde(regla));

        async Task<bool> PermitidoAsync(Guid clienteEmpresarial) =>
            tenant.TenantId == propietario && await usuario.ObtenerUsuarioActualIdAsync() == actor
            && await autorizacion.TieneAsync(CapacidadInbound.GestionarInbound, ct)
            && await autorizacion.TieneAsync(CapacidadInbound.LeerInbound, ct)
            && await autorizacion.TieneAsync(CapacidadInbound.ValidarInbound, ct)
            && await ContratoAccesoAutorizacion.GestionableAsync(clienteEmpresarial, alcance, ct)
            && await alcance.CentroVisibleAsync(centro, ct)
            && await mediador.Send(new LineaInboundVigenteQuery(), ct);
    }
}
