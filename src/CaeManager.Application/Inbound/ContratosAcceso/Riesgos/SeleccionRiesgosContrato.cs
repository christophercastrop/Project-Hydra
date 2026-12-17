using CaeManager.Application.Inbound.CatalogoBase;
using CaeManager.Application.Inbound.ContratosAcceso.QueSeLePedira;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.ContratosAcceso;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.Riesgos;

public readonly record struct ReferenciaRiesgoContrato(Guid Id, Guid Version);

public sealed record SeleccionRiesgosContrato(Guid ContratoOrigenId, Guid VersionContratoOrigen,
    IReadOnlyList<ReferenciaRiesgoContrato> Riesgos)
{
    internal static bool CatalogoRetirado(DbUpdateException ex) =>
        ex.InnerException is System.Data.Common.DbException { SqlState: "23514" } error
        && error.Data["ConstraintName"] is "CK_RiesgosContrato_CatalogoVigente";

    // El llamador ya comprobó la cartera sobre el destino. Nunca se traslada la decisión ni el texto libre.
    internal async Task<RiesgoCatalogo[]?> ResolverAsync(ContratoAcceso destino, Guid propietario,
        IContratosAccesoQueryContext consultas, ICatalogoBaseQueryContext catalogo, CancellationToken ct)
    {
        if (ContratoOrigenId == Guid.Empty || VersionContratoOrigen == Guid.Empty
            || Riesgos is not { Count: > 0 and <= ObtenerQueSeLePediraInboundQuery.MaximoDeActividadesORiesgos })
            return null;
        var seleccion = Riesgos.ToArray();
        var ids = seleccion.Select(r => r.Id).ToArray();
        if (ids.Length == 0 || ids.Distinct().Count() != ids.Length || seleccion.Any(r => r.Id == Guid.Empty || r.Version == Guid.Empty))
            return null;
        var origen = await consultas.ContratosAcceso.AsNoTracking().SingleOrDefaultAsync(c => c.Id == ContratoOrigenId
            && c.TenantId == propietario && !c.EstaEliminado && c.Id != destino.Id
            && c.CentroId == destino.CentroId && c.ClienteEmpresarialId == destino.ClienteEmpresarialId
            && c.Version == VersionContratoOrigen, ct);
        if (origen?.EstadoEfectivo != EstadoContratoAcceso.Finalizado)
            return null;
        var filas = await (
            from r in consultas.RiesgosContrato.AsNoTracking()
            join tipo in catalogo.CatalogoRiesgos.AsNoTracking() on r.RiesgoId equals tipo.Id
            where r.TenantId == propietario && r.ContratoAccesoId == origen.Id && !r.EstaEliminado
                && ids.Contains(r.Id) && r.Validado && !r.Descartado && r.DescripcionOtro == null
                && tipo.Activo && !tipo.EsOtro
            orderby tipo.Id
            select new { r.Id, r.Version, Tipo = tipo }).ToListAsync(ct);
        var versiones = seleccion.ToDictionary(r => r.Id, r => r.Version);
        return filas.Count == ids.Length && filas.All(f => versiones[f.Id] == f.Version)
            && filas.Select(f => f.Tipo.Id).Distinct().Count() == ids.Length
            ? filas.Select(f => f.Tipo).ToArray() : null;
    }
}
