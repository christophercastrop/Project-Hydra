using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.Cumplimiento;

[AreaDelEncargo("ContratosAcceso")]
public sealed record PrepararExpedienteInspeccionInboundQuery(Guid ContratoAccesoId, Guid ParticipacionId,
    Guid? TrabajadorOrigenId, DateOnly Fecha) : IRequest<ExpedienteInspeccionInbound?>;

public sealed record EstadoEnExpediente(Guid TipoDocumentoId, DateOnly ObservadoDesde, EstadoAptitudInbound Estado,
    CausaNoAptitudInbound? Causa, DateOnly? Vencimiento);

public sealed record VeredictoEnExpediente(Guid Id, Guid EvidenciaId, Guid TipoDocumentoId, TipoVeredictoInbound Decision,
    Guid RegistradoPorUsuarioId, DateTime RegistradoEnUtc, DateTime EfectivoDesdeUtc, DateTime MaterializadoEnUtc);

/// <summary>Los veredictos son actos documentados. Un estado puede depender además de equivalencias o excepciones.</summary>
public sealed record ExpedienteInspeccionInbound(Guid ContratoAccesoId, Guid ParticipacionId, Guid EmpresaContratistaId,
    Guid? TrabajadorOrigenId, DateOnly Fecha, DateTime ConsultaUtc, IReadOnlyList<EstadoEnExpediente> EstadosObservados,
    IReadOnlyList<VeredictoEnExpediente> VeredictosMaterializados)
{
    private static readonly JsonSerializerOptions Formato = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public string Cobertura => "Estado observado a la fecha sin datos de salud. Las observaciones históricas pueden incluir documentos de otras Empresas del contrato. La atribución individual requiere verificar el origen. Solo se enumeran veredictos materializados con vínculo comprobable. La ausencia de veredicto no acredita ni descarta una revisión.";

    public byte[] ExportarJson() => JsonSerializer.SerializeToUtf8Bytes(this, Formato);
}

public sealed class PrepararExpedienteInspeccionInboundQueryHandler(
    IAutorizacionInbound autorizacion, IAlcanceDatosService alcance, IInvalidadorAlcance invalidador,
    IContratosAccesoQueryContext contratos, IEstadoCumplimientoInboundQueryContext historial,
    ITiposDocumentoQueryContext tipos, IEvidenciasInboundQueryContext evidencias, IVeredictosInboundQueryContext veredictos,
    ICurrentUserService usuario, IActorAuditoria actor, ITenantActual tenant, IRegistroExportacionService registro,
    TimeProvider reloj) : IRequestHandler<PrepararExpedienteInspeccionInboundQuery, ExpedienteInspeccionInbound?>
{
    public async Task<ExpedienteInspeccionInbound?> Handle(PrepararExpedienteInspeccionInboundQuery request, CancellationToken ct)
    {
        if (!await autorizacion.TieneAsync(CapacidadInbound.ValidarInbound, ct)
            || request.ContratoAccesoId == Guid.Empty || request.ParticipacionId == Guid.Empty
            || request.TrabajadorOrigenId == Guid.Empty || contratos.HayTransaccionAbierta
            || tenant.TenantId is not { } propietario || propietario == Guid.Empty
            || await usuario.ObtenerUsuarioActualIdAsync() is not { } id || id == Guid.Empty)
            return null;

        var identidad = await actor.ObtenerAsync();
        if (identidad.ResolverTipoActor() != TipoActor.Persona || identidad.ActorRealUsuarioId != id
            || identidad.UsuarioSimuladoId.HasValue || identidad.Via is TipoViaAcceso.SesionPrivilegiada or TipoViaAcceso.Desconocida)
            return null;

        var hoy = DiaDeNegocio.Hoy(reloj);
        if (request.Fecha > hoy || request.Fecha == DateOnly.MinValue)
            return null;

        async Task<bool> SigueVigenteAsync() => !contratos.HayTransaccionAbierta && tenant.TenantId == propietario
            && await usuario.ObtenerUsuarioActualIdAsync() == id && await actor.ObtenerAsync() == identidad
            && DiaDeNegocio.Hoy(reloj) == hoy;

        async Task<ContratoAcceso?> VisibleAsync(CancellationToken dentro)
        {
            invalidador.Invalidar();
            if (!await autorizacion.TieneAsync(CapacidadInbound.ValidarInbound, dentro)
                || !await autorizacion.TieneAsync(CapacidadInbound.LeerInbound, dentro)
                || !await alcance.OperaDesdeElLadoDeGestionAsync(dentro)
                || !await alcance.AlcanzaElTenantEnteroAsync(dentro))
                return null;

            var visibles = await ContratoAccesoAutorizacion.VisiblesAsync(contratos.ContratosAcceso.AsNoTracking()
                .Where(c => c.Id == request.ContratoAccesoId && !c.EstaEliminado && c.FechaInicio <= request.Fecha),
                alcance, dentro);
            var centros = await alcance.ObtenerCentroIdsVisiblesAsync(dentro);
            if (centros is not null)
                visibles = visibles.Where(c => centros.Contains(c.CentroId));
            return await visibles.Include(c => c.Participaciones).SingleOrDefaultAsync(dentro);
        }

        Task<ExpedienteInspeccionInbound?> LeerAsync() =>
            historial.EnLecturaConfirmadaAsync<ExpedienteInspeccionInbound?>(async dentro =>
            {
                if (await VisibleAsync(dentro) is null)
                    return null;

                await historial.EsperarRecalculoAsync(request.ContratoAccesoId);
                var instante = reloj.GetUtcNow().UtcDateTime;
                var contrato = await VisibleAsync(dentro);
                var participacion = contrato?.Participaciones.SingleOrDefault(p => p.Id == request.ParticipacionId);
                if (contrato is null || participacion?.TenantContratistaId is not { } tec
                    || contrato.ParticipacionVigenteDe(tec, request.Fecha)?.Id != participacion.Id)
                    return null;

                var vigencia = await historial.VigenciasCumplimientoInbound.AsNoTracking()
                    .Where(v => v.ContratoAccesoId == contrato.Id && v.FechaEfecto <= request.Fecha)
                    .OrderByDescending(v => v.FechaEfecto).ThenByDescending(v => v.Revision).FirstOrDefaultAsync(dentro);
                if (vigencia is null || !vigencia.Cubre(request.Fecha))
                    return null;

                var sujeto = request.TrabajadorOrigenId ?? Guid.Empty;
                var ambito = request.TrabajadorOrigenId.HasValue ? AmbitoAplicacion.Trabajador : AmbitoAplicacion.Empresa;
                var permitidos = tipos.TiposDocumento.AsNoTracking().Where(t => !t.SoloConclusionAptitud
                    && t.AmbitoAplicacion == ambito && (t.Sensibilidad == SensibilidadDocumental.SinDatosPersonales
                        || t.Sensibilidad == SensibilidadDocumental.DatosPersonales));
                var cambios = historial.CambiosCumplimientoInbound.AsNoTracking()
                    .Where(c => c.FechaEfecto >= vigencia.InicioCobertura && c.FechaEfecto <= request.Fecha);
                var estados = from e in historial.EstadosCumplimientoInbound.AsNoTracking()
                              join t in permitidos on e.TipoDocumentoId equals t.Id
                              join c in cambios on e.Id equals c.EstadoCumplimientoId
                              where e.ContratoAccesoId == contrato.Id && e.ParticipacionId == participacion.Id
                                  && e.EmpresaContratistaId == participacion.EmpresaContratistaId
                                  && e.TrabajadorOrigenId == sujeto && !e.SoloEstadoActual
                              group new { e.TipoDocumentoId, c.FechaEfecto, c.Revision, c.Estado, c.Causa, c.Vencimiento }
                                  by e.Id into historialEstado
                              select historialEstado.OrderByDescending(c => c.FechaEfecto).ThenByDescending(c => c.Revision).First();
                // Una retirada es también un cambio. Descartarla antes de elegir el último recuperaría el estado anterior.
                var ultimos = await estados.ToListAsync(dentro);
                var filas = ultimos.Where(c => c.Estado != null).OrderBy(c => c.TipoDocumentoId).ToList();
                if (filas.Count == 0)
                    return null;

                var observados = filas.Select(f => new EstadoEnExpediente(f.TipoDocumentoId, f.FechaEfecto,
                    Enum.Parse<EstadoAptitudInbound>(f.Estado!), f.Causa is { } causa ? Enum.Parse<CausaNoAptitudInbound>(causa) : null,
                    f.Vencimiento)).ToArray();

                var inicio = DiaDeNegocio.InicioEnUtc(participacion.FechaAlta);
                var fin = DiaDeNegocio.InicioEnUtc(request.Fecha.AddDays(1));
                var corte = participacion.CorteRequisitosEnUtc;
                var incluidos = filas.Select(f => f.TipoDocumentoId).ToArray();
                var actos = from v in veredictos.VeredictosInbound.AsNoTracking()
                            join e in evidencias.EvidenciasInbound.AsNoTracking() on v.EvidenciaId equals e.Id
                            join t in permitidos on e.TipoDocumentoId equals t.Id
                            where v.Estado == EstadoVeredictoInbound.Materializado && v.MaterializadoEnUtc != null
                                && v.ContratoAccesoId == contrato.Id && e.ContratoAccesoId == contrato.Id
                                && v.TenantOrigenId == tec && e.TenantOrigenId == tec && v.DocumentoOrigenId == e.DocumentoOrigenId
                                && v.TipoDocumentoId == e.TipoDocumentoId && incluidos.Contains(e.TipoDocumentoId)
                                && e.TrabajadorOrigenId == request.TrabajadorOrigenId && !e.SoloConclusionAptitud
                                && (corte == null || e.SubidoEnUtc > corte)
                                && v.RegistradoEnUtc >= inicio && v.MaterializadoEnUtc < fin && v.MaterializadoEnUtc <= instante
                                && v.EfectivoDesdeUtc <= v.MaterializadoEnUtc && v.RegistradoEnUtc <= v.EfectivoDesdeUtc
                            orderby v.MaterializadoEnUtc, v.Id
                            select new VeredictoEnExpediente(v.Id, e.Id, t.Id, v.Tipo, v.RegistradoPorUsuarioId,
                                v.RegistradoEnUtc, v.EfectivoDesdeUtc, v.MaterializadoEnUtc!.Value);
                return new(contrato.Id, participacion.Id, participacion.EmpresaContratistaId, request.TrabajadorOrigenId,
                    request.Fecha, instante, observados, await actos.ToListAsync(dentro));
            }, ct);

        var copia = await LeerAsync();
        if (copia is null || !await SigueVigenteAsync())
            return null;
        await registro.RegistrarAsync(nameof(ContratoAcceso), copia.EstadosObservados.Count + copia.VeredictosMaterializados.Count,
            new Dictionary<string, string>
            {
                ["finalidad"] = "expediente-inspeccion-inbound",
                ["contratoId"] = request.ContratoAccesoId.ToString("D"),
                ["participacionId"] = request.ParticipacionId.ToString("D"),
                ["fecha"] = request.Fecha.ToString("O", CultureInfo.InvariantCulture),
                ["consultaUtc"] = copia.ConsultaUtc.ToString("O", CultureInfo.InvariantCulture)
            }, ct);
        if (!await SigueVigenteAsync())
            return null;
        var actual = await LeerAsync();
        return actual is not null && actual.EmpresaContratistaId == copia.EmpresaContratistaId
            && actual.EstadosObservados.SequenceEqual(copia.EstadosObservados)
            && actual.VeredictosMaterializados.SequenceEqual(copia.VeredictosMaterializados)
            && await VisibleAsync(ct) is not null
            && await SigueVigenteAsync() ? copia : null;
    }
}
