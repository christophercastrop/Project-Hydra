using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Informes;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.CoordinacionPreventiva;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.AccesoFisico.Presentes;

[AreaDelEncargo("ContratosAcceso")]
public sealed record ObtenerPreviaPermisoTrabajoQuery(Guid CentroId, Guid TrabajoId, Guid VersionTrabajo,
    DateTime DesdeUtc, DateTime HastaUtc) : IRequest<PreviaPermisoTrabajoDto?>;

/// <summary>Solo planificación. Ni la ausencia de cruces ni una medida acordada autorizan el trabajo.</summary>
public sealed record PreviaPermisoTrabajoDto(TrabajoPrevistoDto Trabajo, DateTime DesdeUtc, DateTime HastaUtc,
    Guid? RevisionMatrizId, bool ZonaParalizada, bool HayTrabajosPorRevisar, IReadOnlyList<Guid> TrabajosIncompatibles);

public sealed class ObtenerPreviaPermisoTrabajoQueryHandler(ILectorPlanificacionCentro plan,
    IContratosAccesoQueryContext contratos, IAlcanceDatosService alcance, IAutorizacionInbound autorizacion,
    ISender mediador, IInvalidadorAlcance invalidador, ITenantActual tenant, ICurrentUserService usuario, TimeProvider reloj,
    ILectorMatrizConcurrencia matrices, ILectorSucesosCentro sucesos)
    : IRequestHandler<ObtenerPreviaPermisoTrabajoQuery, PreviaPermisoTrabajoDto?>
{
    public async Task<PreviaPermisoTrabajoDto?> Handle(ObtenerPreviaPermisoTrabajoQuery request, CancellationToken ct)
    {
        if (!await autorizacion.TieneAsync(CapacidadInbound.GestionarInbound, ct)
            || !await autorizacion.TieneAsync(CapacidadInbound.LeerInbound, ct)
            || request.CentroId == Guid.Empty || contratos.HayTransaccionAbierta
            || tenant.TenantId is not { } propietario || propietario == Guid.Empty
            || await usuario.ObtenerUsuarioActualIdAsync() is not { } actor || actor == Guid.Empty
            || !await mediador.Send(new LineaInboundVigenteQuery(), ct)
            || request.TrabajoId == Guid.Empty || request.VersionTrabajo == Guid.Empty
            || request.DesdeUtc.Kind != DateTimeKind.Utc || request.HastaUtc.Kind != DateTimeKind.Utc
            || request.DesdeUtc.Ticks % 10 != 0 || request.HastaUtc.Ticks % 10 != 0
            || request.DesdeUtc >= request.HastaUtc || request.HastaUtc <= reloj.GetUtcNow().UtcDateTime)
            return null;

        var centro = request.CentroId;
        var dia = DiaDeNegocio.De(reloj.GetUtcNow());
        HashSet<Guid>? cartera = null;
        Guid? clienteEmpresarial = null;
        var resultado = await contratos.EnInstantaneaDeLecturaAsync<PreviaPermisoTrabajoDto?>(async dentro =>
        {
            invalidador.Invalidar();
            if (!await Visible(centro, dentro))
                return null;
            cartera = (await ContratoAccesoAutorizacion.CarteraDeClientesEmpresarialesAsync(alcance, dentro))?.ToHashSet();
            clienteEmpresarial = await matrices.ClienteEmpresarialAsync(centro, dentro);
            if (clienteEmpresarial is not { } empresa || cartera is not null && !cartera.Contains(empresa))
                return null;
            var guardada = await matrices.ActualAsync(centro, dentro);
            if (guardada is not null && (guardada.TenantId != propietario || guardada.CentroId != centro))
                return null;
            if (!await plan.CubreFranjaAsync(centro, request.TrabajoId, request.VersionTrabajo,
                request.DesdeUtc, request.HastaUtc, dentro))
                return null;
            var (_, trabajos, franjas) = await ObtenerPlanificacionCentroQueryHandler.CargarAsync(
                plan, contratos, alcance, centro, empresa, request.DesdeUtc, request.HastaUtc, dentro);
            var objetivo = trabajos.SingleOrDefault(t => t.Id == request.TrabajoId && t.Version == request.VersionTrabajo);
            if (objetivo is null)
                return null;
            var paralizada = await sucesos.ParalizadaAsync(centro, objetivo.ZonaId, dentro);
            var revisar = trabajos.Any(t => t.RequiereRevision && t.ZonaId == objetivo.ZonaId);
            var cruces = new List<Guid>();
            if (!objetivo.RequiereRevision && guardada is not null)
            {
                var propia = franjas.Single(f => f.TrabajoProgramadoId == objetivo.Id);
                var pares = guardada.Pares().ToHashSet();
                foreach (var otra in franjas)
                {
                    dentro.ThrowIfCancellationRequested();
                    if (otra.TrabajoProgramadoId == objetivo.Id || otra.ZonaId != propia.ZonaId)
                        continue;
                    var par = new ParActividades(propia.ActividadId, otra.ActividadId);
                    if ((pares.Contains(par) || pares.Contains(new(par.Segunda, par.Primera)))
                        && ConcurrenciaActividades.Detectar([propia, otra], [par], dentro).Any())
                        cruces.Add(otra.TrabajoProgramadoId!.Value);
                }
            }
            return new PreviaPermisoTrabajoDto(objetivo, request.DesdeUtc, request.HastaUtc,
                guardada?.Id, paralizada, revisar, cruces);
        }, ct);

        invalidador.Invalidar();
        if (resultado is null || tenant.TenantId != propietario || await usuario.ObtenerUsuarioActualIdAsync() != actor
            || !await Visible(centro, ct)
            || await matrices.ClienteEmpresarialAsync(centro, ct) != clienteEmpresarial
            || !ObtenerInicioInboundQueryHandler.MismaCartera(cartera, await ContratoAccesoAutorizacion.CarteraDeClientesEmpresarialesAsync(alcance, ct))
            || !await autorizacion.TieneAsync(CapacidadInbound.GestionarInbound, ct)
            || !await autorizacion.TieneAsync(CapacidadInbound.LeerInbound, ct)
            || !await mediador.Send(new LineaInboundVigenteQuery(), ct) || DiaDeNegocio.De(reloj.GetUtcNow()) != dia
            || request.HastaUtc <= reloj.GetUtcNow().UtcDateTime)
            return null;
        return resultado;
    }

    private async Task<bool> Visible(Guid centro, CancellationToken ct) =>
        await alcance.OperaDesdeElLadoDeGestionAsync(ct) && await alcance.CentroVisibleAsync(centro, ct)
        && await contratos.CentrosVigentes.AnyAsync(c => c == centro, ct);
}
