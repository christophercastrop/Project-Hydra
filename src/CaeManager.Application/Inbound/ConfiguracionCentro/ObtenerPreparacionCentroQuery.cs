using CaeManager.Application.Common;
using CaeManager.Application.Inbound.AccesoFisico.Presentes;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Tenants.Encargo;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ConfiguracionCentro;

[AreaDelEncargo("ContratosAcceso")]
public sealed record ObtenerPreparacionCentroQuery(Guid CentroId) : IRequest<PreparacionCentroDto?>;

/// <summary>
/// Inventario previo al contrato. Solo las capas de Centro y Cliente empresarial son conocidas.
/// Las cifras describen la configuración, sin determinar aptitud ni imponer una base común.
/// Las reglas de permisos se omiten cuando falta la capacidad de validación.
/// </summary>
public sealed record PreparacionCentroDto(int RequisitosCentro, int ExigenciasClienteEmpresarial,
    int RequisitosConTipoArchivado, int FormulariosVigentes, int FormulariosParaRevisar,
    int ZonasActivas, bool HayRevisionMatriz, int? ReglasDocumentalesConfiguradas, bool HayCuentaActivaDePorteria);

public interface ILectorPreparacionCentro
{
    Task<PreparacionCentroDto> LeerAsync(Guid tenant, Guid centro, Guid clienteEmpresarial,
        bool incluirReglas, CancellationToken ct);
}

public sealed class ObtenerPreparacionCentroQueryHandler(ILectorPreparacionCentro lector,
    IContratosAccesoQueryContext contratos, ILectorMatrizConcurrencia matrices, IAlcanceDatosService alcance,
    IAutorizacionInbound autorizacion, ITenantActual tenant, ICurrentUserService usuario,
    ISender mediador, IInvalidadorAlcance invalidador)
    : IRequestHandler<ObtenerPreparacionCentroQuery, PreparacionCentroDto?>
{
    public async Task<PreparacionCentroDto?> Handle(ObtenerPreparacionCentroQuery request, CancellationToken ct)
    {
        if (!await autorizacion.TieneAsync(CapacidadInbound.GestionarInbound, ct)
            || !await autorizacion.TieneAsync(CapacidadInbound.LeerInbound, ct)
            || request.CentroId == Guid.Empty || contratos.HayTransaccionAbierta
            || tenant.TenantId is not { } propietario || propietario == Guid.Empty
            || await usuario.ObtenerUsuarioActualIdAsync() is not { } actor || actor == Guid.Empty)
            return null;

        var centro = request.CentroId;
        invalidador.Invalidar();
        if (await EmpresaVisibleAsync(ct) is not { } empresa)
            return null;
        var reglas = await autorizacion.TieneAsync(CapacidadInbound.ValidarInbound, ct);
        var datos = await contratos.EnInstantaneaDeLecturaAsync<PreparacionCentroDto?>(async dentro =>
        {
            if (await matrices.ClienteEmpresarialAsync(centro, dentro) != empresa)
                return null;
            return await lector.LeerAsync(propietario, centro, empresa, reglas, dentro);
        }, ct);

        invalidador.Invalidar();
        if (datos is null || tenant.TenantId != propietario || await usuario.ObtenerUsuarioActualIdAsync() != actor
            || !await autorizacion.TieneAsync(CapacidadInbound.GestionarInbound, ct)
            || !await autorizacion.TieneAsync(CapacidadInbound.LeerInbound, ct)
            || await EmpresaVisibleAsync(ct) != empresa)
            return null;

        return reglas && await autorizacion.TieneAsync(CapacidadInbound.ValidarInbound, ct)
            ? datos : datos with { ReglasDocumentalesConfiguradas = null };

        async Task<Guid?> EmpresaVisibleAsync(CancellationToken token)
        {
            if (!await mediador.Send(new LineaInboundVigenteQuery(), token)
                || !await alcance.CentroVisibleAsync(centro, token)
                || !await contratos.CentrosVigentes.AnyAsync(c => c == centro, token)
                || await matrices.ClienteEmpresarialAsync(centro, token) is not { } id
                || !await ContratoAccesoAutorizacion.GestionableAsync(id, alcance, token))
                return null;
            return id;
        }
    }
}
