using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Domain.Inbound.ContratosAcceso;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.Excepciones;

[AreaDelEncargo("ContratosAcceso")]
public sealed record ObtenerExcepcionesAccesoQuery(Guid ContratoAccesoId) : IRequest<ExcepcionesAccesoDto?>;

public sealed record ExcepcionesAccesoDto(Guid VersionContrato, DateTime ConsultadoEnUtc,
    IReadOnlyList<ExcepcionAccesoDto> Solicitudes);

public sealed record ExcepcionAccesoDto(Guid SolicitudId, Guid ParticipacionId, Guid AsignacionId,
    DateTime DesdeUtc, DateTime HastaUtc, EstadoSolicitudExcepcion Estado, string Motivo, Guid SolicitadaPorUsuarioId,
    DateTime SolicitadaEnUtc, bool? Autorizada, Guid? DecididaPorUsuarioId, DateTime? DecididaEnUtc, string? MotivoDecision,
    Guid? RetiradaPorUsuarioId, DateTime? RetiradaEnUtc, string? MotivoRetirada);

public sealed class ObtenerExcepcionesAccesoQueryHandler(ISolicitudesExcepcionAcceso solicitudes,
    IContratosAccesoQueryContext consultas, ITenantActual tenant, ICurrentUserService usuario,
    IActorAuditoria auditoria, IAlcanceDatosService alcance, IInvalidadorAlcance invalidador,
    IAutorizacionInbound autorizacion, TimeProvider reloj, ISender mediador)
    : IRequestHandler<ObtenerExcepcionesAccesoQuery, ExcepcionesAccesoDto?>
{
    public async Task<ExcepcionesAccesoDto?> Handle(ObtenerExcepcionesAccesoQuery request, CancellationToken ct)
    {
        if (!await autorizacion.TieneAsync(CapacidadInbound.GestionarInbound, ct)
            || !await autorizacion.TieneAsync(CapacidadInbound.LeerInbound, ct)
            || consultas.HayTransaccionAbierta || await GuardaD12.HayImpersonacionAsync(auditoria)
            || tenant.TenantId is not { } propietario || propietario == Guid.Empty
            || await usuario.ObtenerUsuarioActualIdAsync() is not { } actor || actor == Guid.Empty)
            return null;

        var contrato = await VisibleAsync();
        if (contrato is null) return null;
        var filas = await solicitudes.ListarAsync(contrato.Id, ct);
        var ahora = reloj.GetUtcNow().UtcDateTime;
        var comprobar = filas.Any(s => s.RetiradaEnUtc is null && s.Autorizada is not false
            && s.HastaUtc > ahora && s.VersionContrato == contrato.Version);
        var confirmadas = comprobar ? await VinculoExcepcion.ConfirmadasAsync(mediador, contrato, ct) : null;
        var actuales = await solicitudes.ListarAsync(contrato.Id, ct);
        if (!filas.Select(Revision).SequenceEqual(actuales.Select(Revision))) return null;
        // La retirada en el Tenant TEC no modifica ni el contrato ni la solicitud del Tenant TCE.
        // Solo una coincidencia en ambas lecturas puede conservar la decisión de la franja.
        if (confirmadas is not null && actuales.Any(s => s.RetiradaEnUtc is null && s.Autorizada is not false
            && s.HastaUtc > ahora && s.VersionContrato == contrato.Version && confirmadas.ContainsKey(s.AsignacionId)))
        {
            if ((await VisibleAsync())?.Version != contrato.Version) return null;
            var vigentes = await VinculoExcepcion.ConfirmadasAsync(mediador, contrato, ct);
            var trasLectura = await solicitudes.ListarAsync(contrato.Id, ct);
            if (!actuales.Select(Revision).SequenceEqual(trasLectura.Select(Revision))) return null;
            confirmadas = confirmadas.Where(p => vigentes.TryGetValue(p.Key, out var trabajador) && trabajador == p.Value)
                .ToDictionary(p => p.Key, p => p.Value);
        }
        var final = await VisibleAsync();
        var instante = reloj.GetUtcNow().UtcDateTime;
        if (final is null || final.Version != contrato.Version || final.CentroId != contrato.CentroId
            || final.ClienteEmpresarialId != contrato.ClienteEmpresarialId || instante < ahora
            || DiaDeNegocio.De(instante) != DiaDeNegocio.De(ahora))
            return null;

        var resultado = new List<ExcepcionAccesoDto>();
        foreach (var s in actuales)
        {
            if (s.TenantId != propietario || s.CentroId != final.CentroId || s.ContratoAccesoId != final.Id
                || instante < (s.RetiradaEnUtc ?? s.DecididaEnUtc ?? s.SolicitadaEnUtc))
                return null;
            var asignacion = confirmadas is null ? null
                : VinculoExcepcion.Resolver(final, s.ParticipacionId, s.AsignacionId, confirmadas);
            resultado.Add(new(s.Id, s.ParticipacionId, s.AsignacionId, s.DesdeUtc, s.HastaUtc,
                s.Estado(final, asignacion, instante), s.Motivo, s.SolicitadaPorUsuarioId, s.SolicitadaEnUtc,
                s.Autorizada, s.DecididaPorUsuarioId, s.DecididaEnUtc, s.MotivoDecision,
                s.RetiradaPorUsuarioId, s.RetiradaEnUtc, s.MotivoRetirada));
        }
        return new(final.Version, instante, resultado);

        static (Guid, DateTime?, DateTime?) Revision(SolicitudExcepcionAcceso s) => (s.Id, s.DecididaEnUtc, s.RetiradaEnUtc);

        async Task<ContratoAcceso?> VisibleAsync()
        {
            invalidador.Invalidar();
            var fila = await consultas.ContratosAcceso.AsNoTracking().Include(c => c.Participaciones)
                .SingleOrDefaultAsync(c => c.TenantId == propietario && c.Id == request.ContratoAccesoId && !c.EstaEliminado, ct);
            return fila is not null && await alcance.CentroParaGestionVisibleAsync(fila.CentroId, ct)
                && await ContratoAccesoAutorizacion.GestionableAsync(fila.ClienteEmpresarialId, alcance, ct)
                && await consultas.CentrosVigentes.AnyAsync(c => c == fila.CentroId, ct)
                && await mediador.Send(new LineaInboundVigenteQuery(), ct)
                && await autorizacion.TieneAsync(CapacidadInbound.GestionarInbound, ct)
                && await autorizacion.TieneAsync(CapacidadInbound.LeerInbound, ct)
                && !await GuardaD12.HayImpersonacionAsync(auditoria)
                && tenant.TenantId == propietario && await usuario.ObtenerUsuarioActualIdAsync() == actor ? fila : null;
        }
    }
}
