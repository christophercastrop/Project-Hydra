using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.ContratosAcceso.LecturaInbound;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerColaValidacionInbound;

[AreaDelEncargo("ContratosAcceso")]
public sealed record ObtenerDecisionesRevalidacionQuery(Guid CentroId)
    : IRequest<IReadOnlyList<DecisionRevalidacionPendienteDto>>;

public sealed record DecisionRevalidacionPendienteDto(Guid ContratoAccesoId, Guid DocumentoOrigenId,
    Guid DecisionId, Guid RevalidacionId, RevalidacionPendienteInboundDto? Nivel, TipoVeredictoInbound? Tipo,
    DateTime EfectivoDesdeUtc, bool PuedeDeshacer, bool PuedeConfirmar, bool NivelCambiado);

/// <summary>Recuperación interactiva de decisiones aún sin cierre. X-1 registra cada listado en el Tenant propietario.</summary>
public sealed class ObtenerDecisionesRevalidacionQueryHandler(
    IAutorizacionInbound autorizacionInbound, IContratosAccesoQueryContext contratos,
    IAlcanceDatosService alcanceDatos, ICurrentUserService currentUser, IActorAuditoria actorAuditoria,
    IPlantillasRequisitosQueryContext plantillas, ITiposDocumentoQueryContext tipos,
    IEvidenciasInboundQueryContext evidencias, ILectorDocumentosInbound lector, TimeProvider reloj,
    IInvalidadorAlcance invalidador)
    : IRequestHandler<ObtenerDecisionesRevalidacionQuery, IReadOnlyList<DecisionRevalidacionPendienteDto>>
{
    public async Task<IReadOnlyList<DecisionRevalidacionPendienteDto>> Handle(
        ObtenerDecisionesRevalidacionQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.ValidarInbound, cancellationToken)
            || await currentUser.ObtenerUsuarioActualIdAsync() is not { } usuario
            || await GuardaD12.HayImpersonacionAsync(actorAuditoria)
            || (await actorAuditoria.ObtenerAsync()).ActorRealUsuarioId != usuario)
            return [];

        var hoy = DiaDeNegocio.Hoy(reloj);
        var legibles = await LecturaInboundAutoridad.LegiblesAsync(contratos.ContratosAcceso
            .Where(c => c.CentroId == request.CentroId && c.TenantContratistaId != null),
            alcanceDatos, currentUser, cancellationToken);
        var filas = await (from c in legibles
                           join s in plantillas.RevalidacionesRequisito on c.Id equals s.ContratoAccesoId
                           from d in s.Decisiones
                           where s.TenantOrigenId == c.TenantContratistaId && s.TenantId == c.TenantId
                               && d.Estado == EstadoVeredictoInbound.EnVentana
                           orderby d.EfectivoDesdeUtc, d.Id
                           select new
                           {
                               s.ContratoAccesoId,
                               c.Version,
                               s.DocumentoOrigenId,
                               s.TipoDocumentoId,
                               s.TenantOrigenId,
                               Sustituida = plantillas.PlantillasRequisitos.SelectMany(p => p.Requisitos)
                                   .Any(r => r.Id == s.RequisitoId && r.VersionTambienExistentes != null
                                       && r.VersionTambienExistentes != s.RevisionId)
                                   || evidencias.EvidenciasInbound.Any(e => e.Id == s.EvidenciaId
                                       && e.ContratoAccesoId == c.Id && e.TenantOrigenId == s.TenantOrigenId
                                       && e.Version != s.VersionEvidencia),
                               d.RevalidacionId,
                               d.Id,
                               d.Tipo,
                               d.HuellaNivelSha256,
                               d.EfectivoDesdeUtc,
                               Propia = d.RegistradoPorUsuarioId == usuario
                           }).ToListAsync(cancellationToken);
        if (filas.Count == 0)
            return [];

        var versiones = filas.DistinctBy(f => f.ContratoAccesoId).ToDictionary(f => f.ContratoAccesoId, f => f.Version);
        var ids = versiones.Keys.ToArray();
        var originales = await lector.DocumentosAutorizadosAsync(ids, cancellationToken);
        var conclusiones = await evidencias.EvidenciasInbound
            .Where(e => ids.Contains(e.ContratoAccesoId) && e.SoloConclusionAptitud)
            .Select(e => new { e.ContratoAccesoId, e.TenantOrigenId, e.TrabajadorOrigenId, e.TipoDocumentoId })
            .Distinct().ToListAsync(cancellationToken);
        var catalogo = await CatalogoValidacionInbound.LeerAsync(tipos, cancellationToken);
        var niveles = await RevalidacionesEnCola.LeerAsync(legibles, versiones, originales, contratos, plantillas, tipos,
            evidencias, catalogo,
            conclusiones.Select(e => (e.ContratoAccesoId, e.TenantOrigenId, e.TrabajadorOrigenId, e.TipoDocumentoId)),
            hoy, cancellationToken, filas.Select(f => f.Id).ToArray());

        invalidador.Invalidar();
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.ValidarInbound, cancellationToken)
            || await currentUser.ObtenerUsuarioActualIdAsync() != usuario || await GuardaD12.HayImpersonacionAsync(actorAuditoria)
            || (await actorAuditoria.ObtenerAsync()).ActorRealUsuarioId != usuario)
            return [];

        var actuales = await LecturaInboundAutoridad.LegiblesAsync(contratos.ContratosAcceso
            .Where(c => c.CentroId == request.CentroId && ids.Contains(c.Id)), alcanceDatos, currentUser, cancellationToken);
        var autorizados = await actuales.Select(c => new { c.Id, c.Version, c.TenantContratistaId })
            .ToDictionaryAsync(c => c.Id, cancellationToken);
        var ahora = reloj.GetUtcNow().UtcDateTime;
        if (DiaDeNegocio.De(ahora) != hoy)
            return [];
        var propios = originales.SelectMany(par => par.Value.Where(o => o.SubidoPorQuienLee)
            .Select(o => (par.Key, o.DocumentoId))).ToHashSet();
        List<DecisionRevalidacionPendienteDto> resultado = [];
        foreach (var fila in filas)
        {
            if (!autorizados.TryGetValue(fila.ContratoAccesoId, out var actual) || actual.Version != fila.Version
                || actual.TenantContratistaId != fila.TenantOrigenId)
                continue;
            var clave = (fila.ContratoAccesoId, fila.DocumentoOrigenId);
            if (fila.Sustituida && ahora > fila.EfectivoDesdeUtc)
            {
                if (originales.TryGetValue(fila.ContratoAccesoId, out var lista)
                    && lista.Where(o => o.DocumentoId == fila.DocumentoOrigenId).ToArray() is [var original]
                    && !original.SoloConclusionAptitud && catalogo.Resolver(original) is { RevelaSalud: false, SoloConclusionAptitud: false } tipo
                    && tipo.Id == fila.TipoDocumentoId)
                    resultado.Add(new(fila.ContratoAccesoId, fila.DocumentoOrigenId, fila.Id, fila.RevalidacionId,
                        null, null, fila.EfectivoDesdeUtc, false, false, true));
                continue;
            }
            var nivel = niveles.GetValueOrDefault(clave)?.SingleOrDefault(n => n.RevalidacionId == fila.RevalidacionId);
            if (nivel is null)
                continue;
            var cambio = nivel.HuellaNivel() != fila.HuellaNivelSha256;
            var abierta = ahora <= fila.EfectivoDesdeUtc;
            resultado.Add(new(fila.ContratoAccesoId, fila.DocumentoOrigenId, fila.Id, fila.RevalidacionId, nivel, fila.Tipo,
                fila.EfectivoDesdeUtc, abierta && fila.Propia,
                !abierta && !cambio && (fila.Tipo != TipoVeredictoInbound.Validado || !propios.Contains(clave)), cambio));
        }
        return resultado;
    }
}
