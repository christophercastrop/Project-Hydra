using CaeManager.Application.Inbound.ReglasAviso;

namespace CaeManager.Web.Features.Inbound.Configuracion.ReglasAviso;

public partial class ReglasAvisoInbound
{
    private readonly Dictionary<Guid, string> _nombresCentro = [];

    private bool HayFiltrosActivos => _busqueda.Trim().Length > 0 || _estado is not null;

    private void PrepararCentros(IReadOnlyList<CentroReglaAvisoDto> centros)
    {
        _nombresCentro.Clear();
        foreach (var grupo in centros.GroupBy(c => c.Nombre.Trim(), StringComparer.CurrentCultureIgnoreCase))
        {
            var homonimos = grupo.ToList();
            var conCodigo = homonimos.All(c => !string.IsNullOrWhiteSpace(c.CodigoCentro))
                && homonimos.Select(c => c.CodigoCentro).Distinct(StringComparer.CurrentCultureIgnoreCase).Count() == homonimos.Count;
            for (var i = 0; i < homonimos.Count; i++)
            {
                var centro = homonimos[i];
                _nombresCentro[centro.Id] = homonimos.Count == 1 ? centro.Nombre
                    : conCodigo ? $"{centro.Nombre} ({centro.CodigoCentro})" : $"{centro.Nombre} ({i + 1})";
            }
        }
    }

    private string Ambito(AjustesReglaAviso ajustes)
    {
        if (ajustes.TodosLosCentros) return T["Todos"];
        if (ajustes.Centros.Count == 0) return T["SinCentrosActivos"];

        var primero = _nombresCentro[ajustes.Centros[0]];
        return ajustes.Centros.Count == 1 ? primero : T["CentrosAdicionales", primero, ajustes.Centros.Count - 1];
    }

    private IReadOnlyList<CentroReglaAvisoDto> CentrosVisibles =>
        (_datos?.Centros ?? []).Where(c => _nombresCentro[c.Id].Contains(_buscaCentro.Trim(), StringComparison.CurrentCultureIgnoreCase)).ToList();

    private IReadOnlyList<ReglaAvisoDto> BaseFiltrada
    {
        get
        {
            if (_datos is null) return [];
            var q = _busqueda.Trim();
            return _datos.Reglas.Where(r => q.Length == 0 || string.Join(' ', Logica.Nombre(r.Ajustes.Nombre, r.Ajustes.DeSerie), Ambito(r.Ajustes),
                Destinatarios(r.Ajustes), Logica.Cuando(r.Ajustes))
                .Contains(q, StringComparison.CurrentCultureIgnoreCase)
                || r.Ajustes.Centros.Any(id => _nombresCentro[id].Contains(q, StringComparison.CurrentCultureIgnoreCase))).ToList();
        }
    }

    private IReadOnlyList<ReglaAvisoDto> Visibles =>
        BaseFiltrada.Where(r => _estado is null || (_estado == "activa") == r.Activa).ToList();

    private IReadOnlyDictionary<string, int> Recuentos => new Dictionary<string, int>
    {
        ["activa"] = BaseFiltrada.Count(r => r.Activa),
        ["pausada"] = BaseFiltrada.Count(r => !r.Activa),
    };
}
