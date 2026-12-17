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
public sealed record ObtenerPlanificacionCentroQuery(Guid CentroId, DateOnly Dia) : IRequest<PlanificacionCentroDto?>;

public sealed record ZonaPlanificadaDto(Guid Id, Guid Version, string Nombre, DateTime? RetiradaEnUtc);
public sealed record TrabajoPrevistoDto(Guid Id, Guid Version, Guid ContratoAccesoId, Guid EmpresaContratistaId,
    Guid ParticipacionId, Guid ActividadContratoId, Guid ActividadId, Guid ZonaId, DateTime DesdeUtc,
    DateTime HastaUtc, bool RequiereRevision);
public sealed record PlanificacionCentroDto(IReadOnlyList<ZonaPlanificadaDto> Zonas, IReadOnlyList<TrabajoPrevistoDto> Trabajos,
    Guid? RevisionMatrizId, IReadOnlyList<CoincidenciaActividades> Coincidencias, bool HayMasCoincidencias);

public interface ILectorPlanificacionCentro
{
    Task<List<ZonaTrabajoCentro>> ZonasAsync(Guid centro, Guid[] utilizadas, CancellationToken ct);
    Task<List<TrabajoProgramadoCentro>> TrabajosAsync(Guid centro, DateTime desde, DateTime hasta, CancellationToken ct);
}

public sealed class ObtenerPlanificacionCentroQueryHandler(ILectorPlanificacionCentro plan,
    IContratosAccesoQueryContext contratos, IAlcanceDatosService alcance, IAutorizacionInbound autorizacion,
    ISender mediador, IInvalidadorAlcance invalidador, ITenantActual tenant, ICurrentUserService usuario, TimeProvider reloj,
    ILectorMatrizConcurrencia matrices)
    : IRequestHandler<ObtenerPlanificacionCentroQuery, PlanificacionCentroDto?>
{
    public async Task<PlanificacionCentroDto?> Handle(ObtenerPlanificacionCentroQuery request, CancellationToken ct)
    {
        if (!await autorizacion.TieneAsync(CapacidadInbound.GestionarInbound, ct)
            || !await autorizacion.TieneAsync(CapacidadInbound.LeerInbound, ct)
            || request.CentroId == Guid.Empty || contratos.HayTransaccionAbierta
            || tenant.TenantId is not { } propietario || propietario == Guid.Empty
            || await usuario.ObtenerUsuarioActualIdAsync() is not { } actor || actor == Guid.Empty
            || !await mediador.Send(new LineaInboundVigenteQuery(), ct)
            || request.Dia == DateOnly.MinValue || request.Dia == DateOnly.MaxValue)
            return null;

        var centro = request.CentroId;
        var dia = DiaDeNegocio.De(reloj.GetUtcNow());
        HashSet<Guid>? cartera = null;
        Guid? clienteEmpresarial = null;
        var resultado = await contratos.EnInstantaneaDeLecturaAsync<PlanificacionCentroDto?>(async dentro =>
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
            var inicio = DiaDeNegocio.InicioEnUtc(request.Dia);
            var fin = DiaDeNegocio.InicioEnUtc(request.Dia.AddDays(1));
            var trabajos = await plan.TrabajosAsync(centro, inicio, fin, dentro);
            var ids = trabajos.Select(t => t.ContratoAccesoId).Distinct().ToArray();
            var visibles = await ContratoAccesoAutorizacion.VisiblesAsync(contratos.ContratosAcceso.Where(c =>
                ids.Contains(c.Id) && c.CentroId == centro && c.ClienteEmpresarialId == empresa && !c.EstaEliminado), alcance, dentro);
            var porContrato = await visibles.AsNoTracking().Include(c => c.Participaciones).ToDictionaryAsync(c => c.Id, dentro);
            var utilizadas = trabajos.Where(t => porContrato.ContainsKey(t.ContratoAccesoId)).Select(t => t.ZonaId).Distinct().ToArray();
            var zonas = await plan.ZonasAsync(centro, utilizadas, dentro);
            var porZona = zonas.ToDictionary(z => z.Id);
            var actividades = await contratos.ActividadesContrato.AsNoTracking()
                .Where(a => ids.Contains(a.ContratoAccesoId)).ToDictionaryAsync(a => a.Id, dentro);
            var previstos = new List<TrabajoPrevistoDto>();
            var franjas = new List<FranjaActividad>();
            foreach (var t in trabajos)
            {
                dentro.ThrowIfCancellationRequested();
                if (!porContrato.TryGetValue(t.ContratoAccesoId, out var contrato))
                    continue;
                var vigente = porZona.TryGetValue(t.ZonaId, out var zona)
                    && actividades.TryGetValue(t.ActividadContratoId, out var actividad)
                    && contrato.Participaciones.SingleOrDefault(p => p.Id == t.ParticipacionContratoAccesoId) is { } participacion
                    && t.SigueVigente(contrato, participacion, actividad, zona);
                previstos.Add(new(t.Id, t.Version, t.ContratoAccesoId, t.EmpresaContratistaId, t.ParticipacionContratoAccesoId,
                    t.ActividadContratoId, t.ActividadId, t.ZonaId, t.DesdeUtc, t.HastaUtc, !vigente));
                if (vigente)
                    franjas.Add(new(centro, t.ZonaId, t.ContratoAccesoId, t.EmpresaContratistaId, t.ActividadId,
                        t.DesdeUtc < inicio ? inicio : t.DesdeUtc, t.HastaUtc > fin ? fin : t.HastaUtc));
            }

            const int maximo = 200;
            var coincidencias = ConcurrenciaActividades.Detectar(franjas, guardada?.Pares() ?? [], dentro).Take(maximo + 1).ToArray();
            return new PlanificacionCentroDto(zonas.Select(z => new ZonaPlanificadaDto(z.Id, z.Version, z.Nombre, z.RetiradaEnUtc)).ToArray(),
                previstos, guardada?.Id, coincidencias.Take(maximo).ToArray(), coincidencias.Length > maximo);
        }, ct);

        invalidador.Invalidar();
        if (resultado is null || tenant.TenantId != propietario || await usuario.ObtenerUsuarioActualIdAsync() != actor
            || !await Visible(centro, ct)
            || await matrices.ClienteEmpresarialAsync(centro, ct) != clienteEmpresarial
            || !ObtenerInicioInboundQueryHandler.MismaCartera(cartera, await ContratoAccesoAutorizacion.CarteraDeClientesEmpresarialesAsync(alcance, ct))
            || !await autorizacion.TieneAsync(CapacidadInbound.GestionarInbound, ct)
            || !await autorizacion.TieneAsync(CapacidadInbound.LeerInbound, ct)
            || !await mediador.Send(new LineaInboundVigenteQuery(), ct) || DiaDeNegocio.De(reloj.GetUtcNow()) != dia)
            return null;
        return resultado;
    }

    private async Task<bool> Visible(Guid centro, CancellationToken ct) =>
        await alcance.OperaDesdeElLadoDeGestionAsync(ct) && await alcance.CentroVisibleAsync(centro, ct)
        && await contratos.CentrosVigentes.AnyAsync(c => c == centro, ct);
}
