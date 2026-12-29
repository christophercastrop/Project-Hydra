using CaeManager.Application.Inbound.ReglasAviso;
using CaeManager.Web.Components.DesignSystem;

namespace CaeManager.Web.Features.Inbound.Configuracion.ReglasAviso;

public partial class ReglasAvisoInbound
{
    private readonly Dictionary<Guid, string> _nombresCentro = [];

    private bool HayFiltrosActivos => _busqueda.Trim().Length > 0 || _estado is not null;

    private void PrepararCentros(IReadOnlyList<CentroReglaAvisoDto> centros)
    {
        _nombresCentro.Clear();
        var comparador = StringComparer.CurrentCultureIgnoreCase;
        foreach (var grupo in centros.GroupBy(c => c.Nombre.Trim(), comparador))
        {
            var hayHomonimos = grupo.Count() > 1;
            foreach (var centro in grupo)
            {
                var detalle = string.IsNullOrWhiteSpace(centro.CodigoCentro) ? centro.Direccion : centro.CodigoCentro;
                _nombresCentro[centro.Id] = hayHomonimos && !string.IsNullOrWhiteSpace(detalle)
                    ? $"{centro.Nombre.Trim()} ({detalle.Trim()})" : centro.Nombre;
            }
            if (!hayHomonimos) continue;

            IEnumerable<IGrouping<string, CentroReglaAvisoDto>> EtiquetasRepetidas() =>
                grupo.GroupBy(c => _nombresCentro[c.Id].Trim(), comparador).Where(g => g.Count() > 1);

            foreach (var centro in EtiquetasRepetidas().SelectMany(g => g))
            {
                if (!string.IsNullOrWhiteSpace(centro.CodigoCentro) && !string.IsNullOrWhiteSpace(centro.Direccion))
                    _nombresCentro[centro.Id] = $"{centro.Nombre.Trim()} ({centro.CodigoCentro.Trim()} · {centro.Direccion.Trim()})";
            }

            foreach (var repetidos in EtiquetasRepetidas())
            {
                var numero = 1;
                foreach (var centro in repetidos.OrderBy(c => c.Id))
                    _nombresCentro[centro.Id] += $" · {numero++}";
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

    // La franja admite marcar los dos estados a la vez: llegan separados por coma.
    private bool EstadoMarcado(string estado) =>
        SeleccionEstados.Separar(_estado) is var marcados && (marcados.Count == 0 || marcados.Contains(estado));

    private IReadOnlyList<ReglaAvisoDto> Visibles =>
        BaseFiltrada.Where(r => EstadoMarcado(r.Activa ? "activa" : "pausada")).ToList();

    private IReadOnlyDictionary<string, int> Recuentos => new Dictionary<string, int>
    {
        ["activa"] = BaseFiltrada.Count(r => r.Activa),
        ["pausada"] = BaseFiltrada.Count(r => !r.Activa),
    };
}
