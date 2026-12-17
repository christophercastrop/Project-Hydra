using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Comercial;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.Informes;

[AreaDelEncargo("ContratosAcceso")]
public sealed record ObtenerRendimientoTceQuery(DateOnly Desde, DateOnly Hasta) : IRequest<RendimientoTceDto?>;

/// <summary>Los tres recuentos se excluyen entre sí. Incompleto es una causa de rechazo.</summary>
public sealed record DecisionesConfirmadasTce(long Validadas, long Incompletas, long OtrosRechazos)
{
    public long Rechazadas => Incompletas + OtrosRechazos;
    public long Total => Validadas + Rechazadas;
}

/// <summary>
/// Actividad agregada del Tenant TCE hasta el instante de corte. Cuenta veredictos efectivos, no archivos únicos.
/// Cada destino del lote cuenta una vez. Una revisión de nivel es una operación distinta del veredicto original.
/// No aplica cuenta las marcas conservadas por fecha de creación, con independencia de su periodo de vigencia.
/// </summary>
public sealed record RendimientoTceDto(DateOnly Desde, DateOnly Hasta, DateTime CorteUtc,
    DecisionesConfirmadasTce Manuales, DecisionesConfirmadasTce PorLote,
    DecisionesConfirmadasTce RevalidacionesPorNivel, long MarcasNoAplica,
    long OriginalesConTiempoMedible, double? MediaSegundosDesdeSubidaHastaVeredicto)
{
    public string Cobertura => "Veredictos materializados en el periodo y marcas No aplica conservadas. "
        + "Se excluyen los registros directos sin veredicto previo, incluidas las conclusiones de aptitud. "
        + "La media mide tiempo natural desde la subida hasta registrar el veredicto original en cada contrato. "
        + "Excluye las revalidaciones por nivel y las fechas ausentes o incoherentes.";
}

public sealed class ObtenerRendimientoTceQueryHandler(
    IAutorizacionInbound autorizacion, IAlcanceDatosService alcance, IInvalidadorAlcance invalidador,
    IVeredictosInboundQueryContext veredictos, IPlantillasRequisitosQueryContext plantillas, IEvidenciasInboundQueryContext evidencias,
    ILineaInboundQueryContext linea, ICurrentUserService usuario, IActorAuditoria actor, ITenantActual tenant, TimeProvider reloj)
    : IRequestHandler<ObtenerRendimientoTceQuery, RendimientoTceDto?>
{
    private enum Cuenta
    {
        ManualValidada, ManualIncompleta, ManualOtroRechazo,
        LoteValidada, LoteIncompleta, LoteOtroRechazo,
        NivelValidado, NivelIncompleto, NivelOtroRechazo, NoAplica
    }

    public async Task<RendimientoTceDto?> Handle(ObtenerRendimientoTceQuery request, CancellationToken ct)
    {
        if (!await autorizacion.TieneAsync(CapacidadInbound.ValidarInbound, ct)
            || tenant.TenantId is not { } propietario || propietario == Guid.Empty
            || await usuario.ObtenerUsuarioActualIdAsync() is not { } id || id == Guid.Empty)
            return null;

        var identidad = await actor.ObtenerAsync();
        if (identidad.ResolverTipoActor() != TipoActor.Persona || identidad.ActorRealUsuarioId != id
            || identidad.UsuarioSimuladoId.HasValue || identidad.Via is TipoViaAcceso.SesionPrivilegiada or TipoViaAcceso.Desconocida)
            return null;

        async Task<bool> AutorizadoAsync()
        {
            invalidador.Invalidar();
            return tenant.TenantId == propietario && await usuario.ObtenerUsuarioActualIdAsync() == id
                && await actor.ObtenerAsync() == identidad
                && await autorizacion.TieneAsync(CapacidadInbound.ValidarInbound, ct)
                && await autorizacion.TieneAsync(CapacidadInbound.LeerInbound, ct)
                && await alcance.OperaDesdeElLadoDeGestionAsync(ct)
                && await alcance.AlcanzaElTenantEnteroAsync(ct)
                && await LineaInboundVigenteQueryHandler.TieneLineaVigenteAsync(linea, propietario, reloj.GetUtcNow().UtcDateTime, ct);
        }

        var corte = reloj.GetUtcNow().UtcDateTime;
        var hoy = DiaDeNegocio.De(corte);
        if (request.Desde == DateOnly.MinValue || request.Hasta < request.Desde || request.Hasta > hoy
            || !await AutorizadoAsync())
            return null;
        var inicio = DiaDeNegocio.InicioEnUtc(request.Desde);
        var fin = request.Hasta == hoy ? corte : DiaDeNegocio.InicioEnUtc(request.Hasta.AddDays(1));

        // Un solo SELECT para las tres fuentes. Sin agrupaciones por persona, contenido ni lectura entre Tenants.
        var efectivos = veredictos.VeredictosInbound.Where(v => v.TenantId == propietario
                && v.Estado == EstadoVeredictoInbound.Materializado && v.EvidenciaId != null
                && v.MaterializadoEnUtc >= inicio && v.MaterializadoEnUtc < fin
                && (v.Via == ViaVeredictoInbound.Manual || v.Via == ViaVeredictoInbound.Lote));
        var originales = from v in efectivos
                         join e in evidencias.EvidenciasInbound.Where(e => e.TenantId == propietario) on v.EvidenciaId equals e.Id into grupo
                         from e in grupo.DefaultIfEmpty()
                         select new
                         {
                             Clase = v.Via == ViaVeredictoInbound.Manual
                                 ? v.Tipo == TipoVeredictoInbound.Validado ? Cuenta.ManualValidada
                                     : v.CausaRechazo == CausaRechazoEvidenciaInbound.Incompleto ? Cuenta.ManualIncompleta : Cuenta.ManualOtroRechazo
                                 : v.Tipo == TipoVeredictoInbound.Validado ? Cuenta.LoteValidada
                                     : v.CausaRechazo == CausaRechazoEvidenciaInbound.Incompleto ? Cuenta.LoteIncompleta : Cuenta.LoteOtroRechazo,
                             Segundos = e != null && !e.SoloConclusionAptitud && e.ContratoAccesoId == v.ContratoAccesoId
                                 && e.DocumentoOrigenId == v.DocumentoOrigenId && e.TenantOrigenId == v.TenantOrigenId
                                 && e.TipoDocumentoId == v.TipoDocumentoId && e.HuellaSha256 != null && e.HuellaSha256 == v.HuellaOriginalSha256
                                 && e.SubidoEnUtc <= v.RegistradoEnUtc && v.RegistradoEnUtc <= v.MaterializadoEnUtc
                                 ? (v.RegistradoEnUtc - e.SubidoEnUtc!.Value).TotalSeconds : (double?)null
                         };
        var niveles = plantillas.RevalidacionesRequisito.Where(s => s.TenantId == propietario).SelectMany(s => s.Decisiones)
            .Where(d => d.Estado == EstadoVeredictoInbound.Materializado && d.CerradaEnUtc >= inicio && d.CerradaEnUtc < fin)
            .Select(d => new
            {
                Clase = d.Tipo == TipoVeredictoInbound.Validado ? Cuenta.NivelValidado
                    : d.CausaRechazo == CausaRechazoEvidenciaInbound.Incompleto ? Cuenta.NivelIncompleto : Cuenta.NivelOtroRechazo,
                Segundos = (double?)null
            });
        var marcas = plantillas.ExcepcionesRequisito.Where(e => e.TenantId == propietario
                && e.CreadoEnUtc >= inicio && e.CreadoEnUtc < fin)
            .Select(e => new { Clase = Cuenta.NoAplica, Segundos = (double?)null });
        var totales = await originales.Concat(niveles).Concat(marcas).GroupBy(c => c.Clase)
            .Select(g => new
            {
                Cuenta = g.Key,
                Total = g.LongCount(),
                Medibles = g.LongCount(x => x.Segundos != null),
                Segundos = g.Sum(x => x.Segundos) ?? 0
            }).ToListAsync(ct);

        if (!await AutorizadoAsync())
            return null;
        long N(Cuenta cuenta) => totales.SingleOrDefault(t => t.Cuenta == cuenta)?.Total ?? 0;
        var medibles = totales.Sum(t => t.Medibles);
        return new(request.Desde, request.Hasta, corte,
            new(N(Cuenta.ManualValidada), N(Cuenta.ManualIncompleta), N(Cuenta.ManualOtroRechazo)),
            new(N(Cuenta.LoteValidada), N(Cuenta.LoteIncompleta), N(Cuenta.LoteOtroRechazo)),
            new(N(Cuenta.NivelValidado), N(Cuenta.NivelIncompleto), N(Cuenta.NivelOtroRechazo)), N(Cuenta.NoAplica),
            medibles, medibles == 0 ? null : totales.Sum(t => t.Segundos) / medibles);
    }
}
