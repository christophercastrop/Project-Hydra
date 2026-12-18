using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public sealed class InformeSombraInbound(
    CaeManagerDbContext db, ITenantActual tenantActual, ICurrentUserService usuario,
    TenantsSombraInbound tenants, TimeProvider reloj) : IInformeSombraInbound
{
    public Task<IReadOnlyList<ResultadoSombraInbound>> MedirAsync(
        DateTime desdeUtc, DateTime hastaExclusivoUtc, DateTime corteUtc, CancellationToken ct) =>
        LeerAsync(desdeUtc, hastaExclusivoUtc, corteUtc, ct, (tenant, filas, decisiones) =>
            MedicionSombraInbound.CalcularProyecciones(tenant, filas, decisiones, desdeUtc, hastaExclusivoUtc, corteUtc));

    public Task<IReadOnlyList<ComparacionSombraInbound>> CompararAsync(
        DateTime desdeUtc, DateTime separacionUtc, DateTime hastaExclusivoUtc, DateTime corteUtc, CancellationToken ct) =>
        CompararPeriodosAsync(desdeUtc, separacionUtc, hastaExclusivoUtc, corteUtc, null, ct);

    public Task<IReadOnlyList<ComparacionSombraInbound>> CompararConSeguimientoAsync(
        DateTime desdeUtc, DateTime separacionUtc, DateTime hastaExclusivoUtc, DateTime corteUtc, TimeSpan seguimiento, CancellationToken ct) =>
        CompararPeriodosAsync(desdeUtc, separacionUtc, hastaExclusivoUtc, corteUtc, seguimiento, ct);

    public Task<IReadOnlyList<ComparacionSombraInbound>> CompararLiquidacionesAsync(
        DateTime desdeUtc, DateTime separacionUtc, DateTime hastaExclusivoUtc, DateTime corteUtc,
        DateOnly primeraLiquidacion, TimeSpan seguimiento, CancellationToken ct)
    {
        MedicionSombraInbound.SiguienteLiquidacion(primeraLiquidacion);
        return CompararPeriodosAsync(desdeUtc, separacionUtc, hastaExclusivoUtc, corteUtc, seguimiento, ct, primeraLiquidacion);
    }

    private Task<IReadOnlyList<ComparacionSombraInbound>> CompararPeriodosAsync(
        DateTime desdeUtc, DateTime separacionUtc, DateTime hastaExclusivoUtc, DateTime corteUtc, TimeSpan? seguimiento,
        CancellationToken ct, DateOnly? primeraLiquidacion = null)
    {
        if (seguimiento <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(seguimiento));
        MedicionSombraInbound.ExigirPeriodo(desdeUtc, separacionUtc, corteUtc);
        MedicionSombraInbound.ExigirPeriodo(separacionUtc, hastaExclusivoUtc, corteUtc);
        return LeerAsync(desdeUtc, hastaExclusivoUtc, corteUtc, ct, (tenant, filas, decisiones) =>
            MedicionSombraInbound.CompararProyecciones(tenant, filas, decisiones, desdeUtc, separacionUtc,
                hastaExclusivoUtc, corteUtc, seguimiento, primeraLiquidacion));
    }

    private async Task<Guid> ExigirAccesoAsync(DateTime desdeUtc, DateTime hastaExclusivoUtc, DateTime corteUtc)
    {
        MedicionSombraInbound.ExigirPeriodo(desdeUtc, hastaExclusivoUtc, corteUtc);
        if (corteUtc > reloj.GetUtcNow().UtcDateTime)
            throw new ArgumentOutOfRangeException(nameof(corteUtc), "El corte no puede estar en el futuro.");
        if (AmbitoActorAuditoria.TipoActorActual != TipoActor.Sistema
            || AmbitoTenantExplicito.TenantIdActual is not { } tenant || tenant == Guid.Empty
            || tenantActual.TenantId != tenant || !tenants.Habilitados.Contains(tenant)
            || await usuario.ObtenerUsuarioActualIdAsync() is not null)
            throw new InvalidOperationException("La medición exige el Actor Sistema sin sesión en un Tenant TCE habilitado y explícito.");

        return tenant;
    }

    public async Task<IReadOnlyList<CoberturaCapturaSombraInbound>> MedirCapturaAsync(
        DateTime desdeUtc, DateTime hastaExclusivoUtc, DateTime corteUtc, CancellationToken ct)
    {
        var tenant = await ExigirAccesoAsync(desdeUtc, hastaExclusivoUtc, corteUtc);
        var inicio = TechoMicrosegundo(desdeUtc);
        var fin = TechoMicrosegundo(hastaExclusivoUtc);
        // El denominador nace de B-22 incluso en periodos sin una sola observación. Tanto la emisión
        // como el vencimiento forman parte del original que vio el Gestor CAE.
        var observaciones = db.ObservacionesSombraInbound.AsNoTracking().Where(o => o.TenantId == tenant);
        var cierres = from o in observaciones
                      from v in db.VeredictosInbound.AsNoTracking()
                      where o.OcultaAlGestorCae && v.TenantId == tenant && v.TenantOrigenId == o.TenantOrigenId
                          && v.ContratoAccesoId == o.ContratoAccesoId && v.DocumentoOrigenId == o.DocumentoOrigenId
                          && v.RegistradoEnUtc > o.PropuestaEnUtc
                          && (v.Via == ViaVeredictoInbound.Manual || v.Via == ViaVeredictoInbound.Lote)
                          && (v.Estado == EstadoVeredictoInbound.Materializado && v.MaterializadoEnUtc < fin
                              || v.Estado == EstadoVeredictoInbound.Descartado && v.DescartadoEnUtc < fin)
                      select new { o.TenantOrigenId, o.HuellaOriginalSha256, Instante = v.MaterializadoEnUtc ?? v.DescartadoEnUtc };
        var visibles = observaciones.Where(p => !p.OcultaAlGestorCae && p.Propuesta != PropuestaValidacionInbound.Abstenerse
                && p.PropuestaEnUtc < fin)
            .Select(p => new { p.TenantOrigenId, p.HuellaOriginalSha256, Instante = (DateTime?)p.PropuestaEnUtc })
            .Concat(cierres)
            .GroupBy(p => new { p.TenantOrigenId, p.HuellaOriginalSha256 })
            .Select(g => new { g.Key.TenantOrigenId, g.Key.HuellaOriginalSha256, Primera = g.Min(p => p.Instante) });
        var cobertura =
            from v in db.VeredictosInbound.AsNoTracking()
            where v.TenantId == tenant && v.Estado == EstadoVeredictoInbound.Materializado
                && (v.Via == ViaVeredictoInbound.Manual || v.Via == ViaVeredictoInbound.Lote)
                && v.RegistradoEnUtc >= inicio && v.RegistradoEnUtc < fin && v.MaterializadoEnUtc <= corteUtc
            from o in observaciones.Where(o => v.HuellaOriginalSha256 != null
                && o.ContratoAccesoId == v.ContratoAccesoId && o.TenantOrigenId == v.TenantOrigenId
                && o.DocumentoOrigenId == v.DocumentoOrigenId && o.TipoDocumentoId == v.TipoDocumentoId
                && o.HuellaOriginalSha256 == v.HuellaOriginalSha256 && o.FechaEmision == v.FechaEmisionVista
                && o.FechaVencimiento == v.FechaVencimientoVista && o.PropuestaEnUtc < v.RegistradoEnUtc).DefaultIfEmpty()
            join visible in visibles on new { v.TenantOrigenId, v.HuellaOriginalSha256 }
                equals new { visible.TenantOrigenId, HuellaOriginalSha256 = (string?)visible.HuellaOriginalSha256 } into previas
            from visible in previas.DefaultIfEmpty()
            group o by new
            {
                v.Id,
                v.TipoDocumentoId,
                v.Via,
                SinHuella = v.HuellaOriginalSha256 == null,
                // Una exposición previa cuenta aunque corresponda a otro contrato, método o periodo.
                Expuesta = visible.Primera != null && visible.Primera <= v.RegistradoEnUtc
            } into g
            select new
            {
                g.Key.TipoDocumentoId,
                g.Key.Via,
                g.Key.SinHuella,
                g.Key.Expuesta,
                Observada = g.Count(o => o != null) > 0,
                Propuesta = g.Count(o => o != null && o.Propuesta != PropuestaValidacionInbound.Abstenerse) > 0,
                Oculta = g.Count(o => o != null && o.OcultaAlGestorCae && o.Propuesta != PropuestaValidacionInbound.Abstenerse) > 0
            };
        return await cobertura.GroupBy(v => new { v.TipoDocumentoId, v.Via })
            .OrderBy(g => g.Key.TipoDocumentoId).ThenBy(g => g.Key.Via)
            .Select(g => new CoberturaCapturaSombraInbound(g.Key.TipoDocumentoId, g.Key.Via, g.Count(),
                g.Count(v => v.SinHuella), g.Count(v => v.Observada), g.Count(v => v.Propuesta), g.Count(v => v.Oculta))
            {
                ConPropuestaOcultaYExposicion = g.Count(v => v.Oculta && v.Expuesta)
            })
            .ToListAsync(ct);
    }

    private async Task<IReadOnlyList<T>> LeerAsync<T>(DateTime desdeUtc, DateTime hastaExclusivoUtc, DateTime corteUtc,
        CancellationToken ct, Func<Guid, IReadOnlyList<ObservacionValidacionInbound>,
            IReadOnlyList<MedicionSombraInbound.Decision>, IReadOnlyList<T>> calcular)
    {
        var tenant = await ExigirAccesoAsync(desdeUtc, hastaExclusivoUtc, corteUtc);
        // PostgreSQL almacena microsegundos y Npgsql trunca las fracciones. Para [desde, hasta)
        // ambos límites se redondean hacia arriba. El corte inclusivo admite la truncación.
        var inicioSql = TechoMicrosegundo(desdeUtc);
        var finSql = TechoMicrosegundo(hastaExclusivoUtc);
        return await InstantaneaDeLectura.EjecutarEstrictaAsync<IReadOnlyList<T>>(db, async dentro =>
        {
            var observaciones = db.ObservacionesSombraInbound.AsNoTracking()
                .Where(o => o.TenantId == tenant && o.PropuestaEnUtc <= corteUtc);
            var periodo = observaciones.Where(o => o.PropuestaEnUtc >= inicioSql && o.PropuestaEnUtc < finSql);

            // Incluir intentos de otros meses y exposiciones del mismo PDF en otro Centro, solo para
            // originales con alguna propuesta en el periodo. Un reintento no cambia la fecha de la muestra.
            var muestra = observaciones.Where(o => periodo.Any(p => p.TenantOrigenId == o.TenantOrigenId
                && p.HuellaOriginalSha256 == o.HuellaOriginalSha256));
            var filas = await muestra.ToListAsync(dentro);
            if (filas.Count == 0)
                return [];

            var decisiones = await db.VeredictosInbound.AsNoTracking()
                .Where(v => v.TenantId == tenant
                    && (v.Estado == EstadoVeredictoInbound.Materializado && v.MaterializadoEnUtc <= corteUtc
                        || v.Estado == EstadoVeredictoInbound.Descartado && v.DescartadoEnUtc <= corteUtc)
                    && muestra.Any(o => o.TenantOrigenId == v.TenantOrigenId && o.ContratoAccesoId == v.ContratoAccesoId
                        && o.DocumentoOrigenId == v.DocumentoOrigenId))
                .Select(MedicionSombraInbound.Proyectar).ToListAsync(dentro);
            return calcular(tenant, filas.Select(ObservacionValidacionInbound.Desde).ToArray(), decisiones);
        }, ct);
    }

    private static DateTime TechoMicrosegundo(DateTime instante)
    {
        var resto = instante.Ticks % TimeSpan.TicksPerMicrosecond;
        return resto == 0 ? instante : instante.AddTicks(TimeSpan.TicksPerMicrosecond - resto);
    }
}
