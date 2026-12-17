using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.CatalogoBase;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Inbound.ContratosAcceso;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.Riesgos;

[AreaDelEncargo("ContratosAcceso")]
public sealed record ObtenerRiesgosContratoQuery(Guid ContratoAccesoId) : IRequest<RiesgosContratoDto?>;

public sealed record RiesgosContratoDto(Guid VersionContrato, IReadOnlyList<RiesgoContratoDto> Riesgos);
public sealed record RiesgoContratoDto(Guid Id, Guid Version, Guid RiesgoCatalogoId, string Nombre,
    string? DescripcionOtro, bool ActivoEnCatalogo, bool Validado, bool Descartado, bool ReutilizableComoPropuesta);

public sealed class ObtenerRiesgosContratoQueryHandler(IContratosAccesoQueryContext consultas,
    ICatalogoBaseQueryContext catalogo, ITenantActual tenant, ICurrentUserService usuario, IActorAuditoria auditoria,
    IAlcanceDatosService alcance, IInvalidadorAlcance invalidador, IAutorizacionInbound autorizacion, ISender mediador)
    : IRequestHandler<ObtenerRiesgosContratoQuery, RiesgosContratoDto?>
{
    public async Task<RiesgosContratoDto?> Handle(ObtenerRiesgosContratoQuery request, CancellationToken ct)
    {
        if (!await autorizacion.TieneAsync(CapacidadInbound.GestionarInbound, ct)
            || !await autorizacion.TieneAsync(CapacidadInbound.LeerInbound, ct)
            || consultas.HayTransaccionAbierta || request.ContratoAccesoId == Guid.Empty
            || tenant.TenantId is not { } propietario || propietario == Guid.Empty
            || await usuario.ObtenerUsuarioActualIdAsync() is not { } actor || actor == Guid.Empty
            || await GuardaD12.HayImpersonacionAsync(auditoria) || !await mediador.Send(new LineaInboundVigenteQuery(), ct))
            return null;

        var contrato = await VisibleAsync(ct);
        if (contrato is null)
            return null;
        var finalizado = contrato.EstadoEfectivo == EstadoContratoAcceso.Finalizado;
        var filas = await (
            from r in consultas.RiesgosContrato.AsNoTracking()
            join tipo in catalogo.CatalogoRiesgos.AsNoTracking() on r.RiesgoId equals tipo.Id
            where r.TenantId == propietario && r.ContratoAccesoId == contrato.Id && !r.EstaEliminado
            orderby tipo.Nombre, r.Id
            select new RiesgoContratoDto(r.Id, r.Version, tipo.Id, tipo.Nombre, r.DescripcionOtro,
                tipo.Activo, r.Validado, r.Descartado, finalizado && tipo.Activo && !tipo.EsOtro && r.Validado && !r.Descartado))
            .ToListAsync(ct);
        if (await VisibleAsync(ct) is not { } actual || actual.Version != contrato.Version
            || actual.CentroId != contrato.CentroId || actual.ClienteEmpresarialId != contrato.ClienteEmpresarialId
            || !await autorizacion.TieneAsync(CapacidadInbound.GestionarInbound, ct)
            || !await autorizacion.TieneAsync(CapacidadInbound.LeerInbound, ct)
            || !await mediador.Send(new LineaInboundVigenteQuery(), ct) || await GuardaD12.HayImpersonacionAsync(auditoria)
            || tenant.TenantId != propietario || await usuario.ObtenerUsuarioActualIdAsync() != actor)
            return null;
        return new(contrato.Version, filas);

        async Task<ContratoAcceso?> VisibleAsync(CancellationToken token)
        {
            invalidador.Invalidar();
            var fila = await consultas.ContratosAcceso.AsNoTracking().SingleOrDefaultAsync(c =>
                c.Id == request.ContratoAccesoId && c.TenantId == propietario && !c.EstaEliminado, token);
            return fila is not null && await ContratoAccesoAutorizacion.GestionableAsync(fila.ClienteEmpresarialId, alcance, token)
                && await alcance.CentroVisibleAsync(fila.CentroId, token)
                && await consultas.CentrosVigentes.AnyAsync(c => c == fila.CentroId, token) ? fila : null;
        }
    }
}
