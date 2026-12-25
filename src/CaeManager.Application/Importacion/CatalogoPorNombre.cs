using CaeManager.Domain.Common;
using CaeManager.Domain.Trabajadores;

namespace CaeManager.Application.Importacion;

/// <summary>Resultado de buscar un nombre en un <see cref="CatalogoPorNombre{TValor}"/>.</summary>
public enum ResultadoBusquedaPorNombre
{
    NoExiste,
    Unico,
    Ambiguo,

    /// <summary>El archivo lo declaró en una fila que no se admite (<see cref="CatalogoPorNombre{TValor}.Rechazar"/>).</summary>
    Rechazado,
}

/// <summary>
/// Diccionario nombre → entidad para los emparejamientos de la importación (Centros, razón social de Empresa y
/// Tipos de documento), sin distinguir mayúsculas y que NO falla ni elige al azar cuando dos entidades distintas
/// comparten nombre: la búsqueda devuelve «no existe», «único», «ambiguo» o «rechazado».
///
/// Sustituye a <c>ToDictionaryAsync</c> (lanzaba <see cref="ArgumentException"/> con una clave repetida y tumbaba
/// la importación entera, contra el éxito parcial de DCR-12 B) y a <c>TryAdd</c> (asignaba a la entidad que
/// llegara primera, que puede ser la equivocada). Dos Centros llamados igual bajo distintos Clientes empresariales,
/// o dos razones sociales / Tipos de documento que solo difieren en mayúsculas (los índices únicos de la base
/// distinguen mayúsculas), son datos legítimos: la fila que los cite se omite con su causal propia, y las demás
/// filas del archivo siguen.
///
/// Es pública porque los lectores de Excel de Infrastructure resuelven nombres dentro del archivo con la misma regla.
/// </summary>
public sealed class CatalogoPorNombre<TValor>
{
    private readonly Dictionary<string, List<TValor>> _entradas = new(StringComparer.OrdinalIgnoreCase);
    private readonly IEqualityComparer<TValor> _igualdad;

    /// <param name="igualdad">Qué es «la misma entidad» (por defecto, la igualdad de <typeparamref name="TValor"/>): la misma entidad leída dos veces no es una homónima.</param>
    public CatalogoPorNombre(IEqualityComparer<TValor>? igualdad = null) => _igualdad = igualdad ?? EqualityComparer<TValor>.Default;

    public static CatalogoPorNombre<TValor> De<TOrigen>(
        IEnumerable<TOrigen> elementos, Func<TOrigen, string> nombre, Func<TOrigen, TValor> valor)
    {
        var catalogo = new CatalogoPorNombre<TValor>();
        foreach (var elemento in elementos)
            catalogo.Agregar(nombre(elemento), valor(elemento));
        return catalogo;
    }

    /// <summary>Registra una entidad. La misma entidad dos veces cuenta como una; otra distinta con el mismo nombre vuelve ambiguo el nombre.</summary>
    public void Agregar(string nombre, TValor valor)
    {
        if (!_entradas.TryGetValue(nombre, out var lista))
            _entradas[nombre] = lista = [];
        if (!lista.Contains(valor, _igualdad))
            lista.Add(valor);
    }

    private readonly HashSet<string> _fijados = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Declara a qué entidad se refiere el nombre cuando la fuente la identifica por otra clave (la hoja Clientes, por
    /// CIF). Desambigua solo si la entidad ya era una de las candidatas con ese nombre y nadie lo había fijado antes a
    /// otra: si el nombre lo llevaba otra entidad, o ya lo fijó otra fila, queda AMBIGUO. Nunca gana la última fila ni
    /// se pisa a otra entidad que ya llevaba ese nombre.
    /// </summary>
    public void Fijar(string nombre, TValor valor)
    {
        var esCandidata = _entradas.TryGetValue(nombre, out var lista) && lista.Contains(valor, _igualdad);
        if (esCandidata && (!_fijados.Contains(nombre) || lista!.Count == 1))
            _entradas[nombre] = [valor];
        else
            Agregar(nombre, valor);
        _fijados.Add(nombre);
    }

    private readonly HashSet<string> _rechazados = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// La fila que declara el nombre lo ata por su clave a una entidad que no se admite aquí. Nada que lo cite se resuelve,
    /// tampoco a otra entidad que ya lo llevara ni a la que otra fila fije después: el archivo se refería a la rechazada.
    /// </summary>
    public void Rechazar(string nombre) => _rechazados.Add(nombre);

    /// <summary>
    /// Qué entidades ve el acto (autoridad acotada). Si se fija, la ambigüedad solo cuenta las homónimas VISIBLES: que haya
    /// otra homónima fuera del ámbito no puede cambiar el resultado de quien no la ve (sería un oráculo de multiplicidad).
    /// Con una sola visible se resuelve a ella. Con ninguna visible se devuelve la primera candidata. Corresponde al
    /// llamador autorizar la entidad antes de usarla y decidir la causal para la hoja.
    /// </summary>
    public Func<TValor, bool>? EsVisible { get; set; }

    public ResultadoBusquedaPorNombre Buscar(string nombre, out TValor? valor)
    {
        valor = default;
        if (_rechazados.Contains(nombre))
            return ResultadoBusquedaPorNombre.Rechazado;
        if (!_entradas.TryGetValue(nombre, out var lista) || lista.Count == 0)
            return ResultadoBusquedaPorNombre.NoExiste;
        if (lista.Count > 1 && EsVisible is not null)
        {
            var visibles = lista.Where(EsVisible).ToList();
            if (visibles.Count <= 1)
            {
                valor = visibles.Count == 1 ? visibles[0] : lista[0];
                return ResultadoBusquedaPorNombre.Unico;
            }
        }
        if (lista.Count > 1)
            return ResultadoBusquedaPorNombre.Ambiguo;
        valor = lista[0];
        return ResultadoBusquedaPorNombre.Unico;
    }

    /// <summary>Todas las entradas (un nombre ambiguo aparece una vez por entidad).</summary>
    public IEnumerable<(string Nombre, TValor Valor)> Entradas =>
        _entradas.SelectMany(e => e.Value.Select(v => (e.Key, v)));

    public ResultadoBusquedaPorNombre Buscar(string nombre) => Buscar(nombre, out _);
}

/// <summary>
/// DNI de Trabajadores en la Papelera: el índice único <c>(TenantId, Dni)</c> incluye a los eliminados, así que dar
/// de alta uno con ese DNI haría fallar el guardado entero (23505) aunque el diccionario de Trabajadores activos no
/// lo vea. Se calcula una vez sobre los DNI del plan, ya normalizados.
/// </summary>
internal static class DnisEnPapelera
{
    public static string Normalizar(string dni) => ValidadorIdentificacion.Normalizar(dni) ?? dni.Trim().ToUpperInvariant();

    /// <summary>
    /// Los DNI de <paramref name="dnis"/> que están en la Papelera del Tenant propietario, comparables con
    /// <see cref="Normalizar"/>. No devuelve ningún dato del Trabajador eliminado.
    /// </summary>
    public static async Task<IReadOnlySet<string>> ObtenerAsync(
        ITrabajadorRepository repositorio, IEnumerable<string> dnis, CancellationToken cancellationToken)
    {
        var normalizados = dnis.Select(Normalizar).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return await repositorio.ObtenerDnisEnPapeleraAsync(normalizados, cancellationToken);
    }

    public static string Motivo(string dni) =>
        $"El DNI {dni} corresponde a un trabajador que está en la Papelera: restáuralo desde la Papelera y vuelve a importar el archivo. " +
        "Mientras esté allí no se puede dar de alta otro trabajador con el mismo DNI.";
}
