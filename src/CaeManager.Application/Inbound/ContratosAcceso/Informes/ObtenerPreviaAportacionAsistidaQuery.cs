using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.ContratosAcceso.PendientesValidacion;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Common;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.Informes;

[AreaDelEncargo("ContratosAcceso")]
public sealed record ObtenerPreviaAportacionAsistidaQuery(
    Guid ContratoAccesoId, Guid EmpresaContratistaId, Guid TipoDocumentoId, Guid? TrabajadorOrigenId = null)
    : IRequest<PreviaAportacionAsistidaDto?>
{
    public ReferenciaAdjuntoRecibido? Adjunto { get; init; }
}

public enum SituacionAportacionAsistida
{
    ComprobarOriginal,
    RevisarCola,
    RevisarRevalidacion
}

/// <summary>Localiza un requisito de acceso. Ningún estado habilita una subida ni acredita la procedencia del original.</summary>
public sealed record PreviaAportacionAsistidaDto(
    Guid CentroId, Guid ContratoAccesoId, Guid VersionContrato, Guid ParticipacionId, Guid EmpresaContratistaId,
    Guid? TrabajadorOrigenId, Guid TipoDocumentoId, string Requisito, SituacionAportacionAsistida Situacion)
{
    public ProcedenciaAdjuntoDto? Procedencia { get; init; }
}

public sealed class ObtenerPreviaAportacionAsistidaQueryHandler(
    IContratosAccesoQueryContext contratos, IEvidenciasInboundQueryContext evidencias,
    IPendientesValidacionInboundQueryContext pendientes, IVeredictosInboundQueryContext veredictos,
    IPlantillasRequisitosQueryContext plantillas, ITiposDocumentoQueryContext tipos, IAlcanceDatosService alcance,
    IAutorizacionInbound autorizacion, ISender mediador, IInvalidadorAlcance invalidador, ICurrentUserService usuario,
    IActorAuditoria auditoria, TimeProvider reloj)
    : IRequestHandler<ObtenerPreviaAportacionAsistidaQuery, PreviaAportacionAsistidaDto?>
{
    public async Task<PreviaAportacionAsistidaDto?> Handle(ObtenerPreviaAportacionAsistidaQuery request, CancellationToken ct)
    {
        if (!await autorizacion.TieneAsync(CapacidadInbound.GestionarInbound, ct)
            || await usuario.ObtenerUsuarioActualIdAsync() is not { } actor || actor == Guid.Empty
            || request.ContratoAccesoId == Guid.Empty || request.EmpresaContratistaId == Guid.Empty
            || request.TipoDocumentoId == Guid.Empty || request.TrabajadorOrigenId == Guid.Empty)
            return null;

        var hoy = DiaDeNegocio.De(reloj.GetUtcNow().UtcDateTime);
        async Task<bool> AutorizadoAsync(CancellationToken token) =>
            await autorizacion.TieneAsync(CapacidadInbound.GestionarInbound, token)
            && await autorizacion.TieneAsync(CapacidadInbound.ValidarInbound, token)
            && await autorizacion.TieneAsync(CapacidadInbound.LeerInbound, token)
            && await alcance.OperaDesdeElLadoDeGestionAsync(token)
            && await mediador.Send(new LineaInboundVigenteQuery(), token)
            && await usuario.ObtenerUsuarioActualIdAsync() == actor
            && await auditoria.ObtenerAsync() == ActorAuditoria.Normal(actor)
            && DiaDeNegocio.De(reloj.GetUtcNow().UtcDateTime) == hoy;

        async Task<PreviaAportacionAsistidaDto?> LeerAsync(CancellationToken token)
        {
            invalidador.Invalidar();
            if (!await AutorizadoAsync(token))
                return null;
            var visibles = await ContratoAccesoAutorizacion.VisiblesAsync(
                contratos.ContratosAcceso.AsNoTracking().Where(c => c.Id == request.ContratoAccesoId), alcance, token);
            var centro = await visibles.Select(c => (Guid?)c.CentroId).SingleOrDefaultAsync(token);
            if (centro is not { } id || !await alcance.CentroVisibleAsync(id, token)
                || !await contratos.CentrosVigentes.AnyAsync(c => c == id, token))
                return null;

            var centros = await ValoracionCumplimientoInbound.CargarCentrosAsync(
                contratos, evidencias, plantillas, tipos, alcance, [id], hoy, token, soloContrato: request.ContratoAccesoId);
            if (centros is not [var datos] || datos.Contratos is not [var contrato]
                || contrato.TenantContratistaId is not { } tec || tec == Guid.Empty || tec == contrato.TenantId
                || contrato.ParticipacionVigenteDe(tec, hoy) is not { } actual
                || actual.EmpresaContratistaId != request.EmpresaContratistaId)
                return null;

            // El índice B-21 identifica al Tenant TEC del vínculo directo. No extrapolar a otra Participación.
            if (request.TrabajadorOrigenId is { } trabajador && !datos.Evidencias[contrato.Id].Any(e =>
                    e.TenantOrigenId == tec && e.TrabajadorOrigenId == trabajador && actual.AdmiteSubida(e.SubidoEnUtc)
                    && !e.SoloConclusionAptitud && datos.Exigencias.Tipo(e.TipoDocumentoId)?.RevelaSalud == false))
                return null;
            var filas = ValoracionCumplimientoInbound.ValorarPorParticipacion(datos, hoy)
                .Where(p => p.Participacion.Id == actual.Id).SelectMany(p => p.Requisitos)
                .Where(r => r.TipoDocumentoId == request.TipoDocumentoId && r.TrabajadorOrigenId == request.TrabajadorOrigenId)
                .ToArray();
            if (filas is not [var fila] || fila.ReservadoEnPrevision || fila.Valorado.RevelaSalud
                || fila.Valorado.NoAplica || fila.Valorado.Resultado.Estado == EstadoAptitudInbound.Apto)
                return null;

            var tiposPosibles = fila.TiposPorNivel.SelectMany(n => n).Distinct().ToArray();
            var entradas = await PendientesSinVeredicto.AlCorte(pendientes.PendientesValidacionInbound.AsNoTracking(),
                    contratos.ContratosAcceso, evidencias.EvidenciasInbound, veredictos.VeredictosInbound, reloj.GetUtcNow().UtcDateTime)
                .Where(p => p.ContratoAccesoId == contrato.Id && p.TrabajadorOrigenId == request.TrabajadorOrigenId
                    && p.TipoDocumentoId != null && tiposPosibles.Contains(p.TipoDocumentoId.Value))
                .Select(p => p.SubidoEnUtc).ToListAsync(token);
            // Una coincidencia parcial basta para comprobar la cola. Sin fecha no se atribuye a un reingreso.
            var situacion = fila.Valorado.HayRevalidacionPendiente ? SituacionAportacionAsistida.RevisarRevalidacion
                : entradas.Any(fecha => (fecha.HasValue || contrato.Participaciones.Count == 1) && actual.AdmiteSubida(fecha))
                    ? SituacionAportacionAsistida.RevisarCola
                : SituacionAportacionAsistida.ComprobarOriginal;
            ProcedenciaAdjuntoDto? procedencia = null;
            if (request.Adjunto is { } adjunto)
            {
                procedencia = await mediador.Send(new ObtenerProcedenciaAdjuntoQuery(
                    contrato.TenantId, actual.EmpresaContratistaId, adjunto), token);
                if (procedencia is null || procedencia.Referencia != adjunto || !actual.AdmiteSubida(procedencia.FechaIngestaUtc))
                    return null;
            }
            return new(id, contrato.Id, contrato.Version, actual.Id, actual.EmpresaContratistaId,
                fila.TrabajadorOrigenId, fila.TipoDocumentoId, fila.Valorado.Nombre, situacion)
            { Procedencia = procedencia };
        }

        var primera = await contratos.EnInstantaneaDeLecturaAsync<PreviaAportacionAsistidaDto?>(LeerAsync, ct);
        if (primera is null || await contratos.EnInstantaneaDeLecturaAsync<PreviaAportacionAsistidaDto?>(LeerAsync, ct) != primera)
            return null;
        invalidador.Invalidar();
        if (!await AutorizadoAsync(ct) || !await alcance.CentroVisibleAsync(primera.CentroId, ct)
            || !await contratos.CentrosVigentes.AnyAsync(c => c == primera.CentroId, ct))
            return null;
        var actuales = await ContratoAccesoAutorizacion.VisiblesAsync(contratos.ContratosAcceso.AsNoTracking()
            .Where(c => c.Id == primera.ContratoAccesoId && c.Version == primera.VersionContrato), alcance, ct);
        var vigente = await actuales.Select(c => new { c.TenantId }).SingleOrDefaultAsync(ct);
        if (vigente is null)
            return null;
        if (request.Adjunto is { } referencia && await mediador.Send(new ObtenerProcedenciaAdjuntoQuery(
                vigente.TenantId, primera.EmpresaContratistaId, referencia), ct) != primera.Procedencia)
            return null;
        return primera;
    }
}
