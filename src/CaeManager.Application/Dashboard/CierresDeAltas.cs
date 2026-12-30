using CaeManager.Application.Centros;

namespace CaeManager.Application.Dashboard;

/// <summary>Solo una exención confirmada deja pendiente el cobro al restaurar un Centro de Trabajo.</summary>
internal sealed class CierresDeAltas
{
    private readonly HashSet<(int, int)> meses = [];
    private readonly HashSet<(Guid Centro, DateTime Alta)> exentas = [];
    private readonly HashSet<(Guid ClienteEmpresarial, DateTime Alta)> exentasSinId = [];
    private readonly Dictionary<Guid, DateTime> primerCobro = [];

    internal CierresDeAltas(IReadOnlyDictionary<(int Anyo, int Mes), IReadOnlyList<AltaCentroDelMes>?>? fotos = null)
    {
        if (fotos is null) return;
        foreach (var (mes, altas) in fotos)
        {
            meses.Add(mes);
            // Una foto sin desglose ya contó las creaciones en bruto.
            if (altas is null) continue;
            foreach (var alta in altas)
            {
                if (alta.CentroId is not { } id) continue;
                if (!alta.Cobrable)
                    exentas.Add((id, alta.AltaUtc));
                else if (!primerCobro.TryGetValue(id, out var anterior) || alta.AltaUtc < anterior)
                    primerCobro[id] = alta.AltaUtc;
            }

            // En una foto anterior sin identificadores, una coincidencia ambigua con un cobro
            // no permite afirmar que este Centro de Trabajo estuviera exento.
            foreach (var grupo in altas.Where(a => a.CentroId is null).GroupBy(a => (a.ClienteEmpresarialId, a.AltaUtc)))
                if (grupo.All(a => !a.Cobrable))
                    exentasSinId.Add(grupo.Key);
        }
    }

    internal bool Cerrado(int anyo, int mes) => meses.Contains((anyo, mes));

    internal DateTime? PrimerCobro(Guid centroId) =>
        primerCobro.TryGetValue(centroId, out var cobro) ? cobro : null;

    internal bool Exenta(CentroMedido centro, DateTime alta) =>
        exentas.Contains((centro.Id, alta)) || exentasSinId.Contains((centro.ClienteEmpresarialId, alta));
}
