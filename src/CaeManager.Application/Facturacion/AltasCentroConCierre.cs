using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Dashboard;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Facturacion;

internal sealed class HistorialAltasCentro(ITenantActual tenantActual, ICierresCuadroDireccion cierres) : IHistorialAltasCentro
{
    public async Task<IReadOnlyDictionary<(int Anyo, int Mes), IReadOnlyList<AltaCentroDelMes>?>> LeerAsync(
        (int Anyo, int Mes) desde, IReadOnlySet<Guid> clientesVisibles, CancellationToken ct)
    {
        var tenantId = tenantActual.TenantId ?? throw new InvalidOperationException("Falta el Tenant propietario.");
        var desdeAnyoMes = desde.Anyo * 100 + desde.Mes;
        var fotos = await cierres.CierresMensuales
            .Where(c => c.TenantId == tenantId && c.ReabiertoEnUtc == null
                && c.Anyo * 100 + c.Mes >= desdeAnyoMes)
            .Select(c => new { c.Anyo, c.Mes, c.FotoJson }).ToListAsync(ct);
        var resultado = new Dictionary<(int, int), IReadOnlyList<AltaCentroDelMes>?>();
        foreach (var foto in fotos)
            resultado.Add((foto.Anyo, foto.Mes), FotoCierreMensual.Leer(foto.FotoJson).AltasParaCobro?
                .Where(a => clientesVisibles.Contains(a.ClienteEmpresarialId)).ToList());
        return resultado;
    }
}

internal sealed class AltasCentroConCierre(
    ITenantActual tenantActual, ICierresCuadroDireccion cierres, IAltasCentroEnVivo medicion) : IAltasCentro
{
    public async Task<IReadOnlyList<AltaCentroDelMes>?> LeerAsync(DateTime inicio, DateTime corte,
        IReadOnlyList<Guid> clientesVisibles, CancellationToken ct)
    {
        var tenantId = tenantActual.TenantId ?? throw new InvalidOperationException("Falta el Tenant propietario.");
        var mes = CaeManager.Domain.Common.DiaDeNegocio.De(inicio);
        var foto = await cierres.CierresMensuales
            .Where(c => c.TenantId == tenantId && c.Anyo == mes.Year && c.Mes == mes.Month && c.ReabiertoEnUtc == null)
            .Select(c => c.FotoJson).SingleOrDefaultAsync(ct);

        if (foto is null)
            return await medicion.MedirAltasAsync(inicio, corte, clientesVisibles, ct);

        // Una foto antigua sin desglose conserva el cálculo anterior.
        return FotoCierreMensual.Leer(foto).AltasParaCobro?.Where(a =>
            clientesVisibles.Contains(a.ClienteEmpresarialId) && a.AltaUtc <= corte).ToList();
    }
}
