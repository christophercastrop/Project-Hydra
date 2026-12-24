using CaeManager.Application.Common;
using CaeManager.Application.Gestiones.Queries.GestionesAutomaticas;
using CaeManager.Domain.Gestiones;
using CaeManager.Web.Components;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Gestiones.Components;
using Microsoft.AspNetCore.Components;

namespace CaeManager.Web.Features.Gestiones.Pages;

/// <summary>
/// Listado de Gestiones automáticas. La búsqueda y los filtros viven en la URL: de ahí salen los enlaces, la vista
/// recordada y los filtros guardados. La consulta trae el conjunto entero y se filtra en memoria.
/// </summary>
public partial class GestionesAutomaticas
{
    /// <summary>
    /// Valor de «estado» en la URL para «Todas». Sin «estado» la franja sale en «En curso», así que «Todas» necesita
    /// un valor propio para poder enlazarse, recordarse y guardarse.
    /// </summary>
    private const string EstadoTodas = "Todas";

    private const string EstadoPorDefecto = nameof(EstadoGestionAutomatica.EnCurso);

    private const string PantallaDeFiltrosGuardados =
        CaeManager.Application.Configuracion.Commands.GuardarFiltro.PantallasConFiltrosGuardados.GestionesAutomaticas;

    /// <summary>Los parámetros de la URL que forman la vista: los que se recuerdan y se guardan en un filtro.</summary>
    public static readonly IReadOnlyList<string> ParametrosDeVista = ["q", "origen", "empresa", "plataforma", "estado"];

    private static readonly (EstadoGestionAutomatica Estado, string Clave)[] Estados =
    [
        (EstadoGestionAutomatica.EnCurso, "AutoEstadoEnCurso"),
        (EstadoGestionAutomatica.PendienteDeValidar, "AutoEstadoPendienteDeValidar"),
        (EstadoGestionAutomatica.Cerrada, "AutoEstadoCerrada"),
        (EstadoGestionAutomatica.Sustituida, "AutoEstadoSustituida")
    ];

    [Inject] private NavigationManager NavigationManager { get; set; } = default!;

    [SupplyParameterFromQuery(Name = "q")] private string? BusquedaEnUrl { get; set; }

    [SupplyParameterFromQuery(Name = "origen")] private string? OrigenEnUrl { get; set; }

    [SupplyParameterFromQuery(Name = "empresa")] private string? EmpresaEnUrl { get; set; }

    [SupplyParameterFromQuery(Name = "plataforma")] private string? PlataformaEnUrl { get; set; }

    [SupplyParameterFromQuery(Name = "estado")] private string? EstadoEnUrl { get; set; }

    private readonly ConexionFiltrosGuardados _filtrosGuardados = new();
    private readonly ConexionVistaRecordada _vistaRecordada = new();

    private IReadOnlyList<GestionAutomaticaResumenDto> _filas = [];
    private string? _estado = EstadoPorDefecto;
    private string _busqueda = string.Empty;
    private string _origen = string.Empty;
    private string _empresa = string.Empty;
    private string _plataforma = string.Empty;
    private bool _cargando = true;
    private bool _error;

    // «Continuar» mientras la Gestión sigue abierta, «Ver» cuando ya no. Las dos secundarias: ningún primario por fila.
    private static bool Pendiente(GestionAutomaticaResumenDto fila) =>
        fila.Estado is EstadoGestionAutomatica.EnCurso or EstadoGestionAutomatica.PendienteDeValidar;

    private static string ClaveOrigen(OrigenGestionAutomatica origen) =>
        origen == OrigenGestionAutomatica.RenovacionDocumento ? "AutoOrigenRenovacion" : "AutoOrigenAlta";

    protected override Task OnInitializedAsync() => CargarAsync();

    protected override void OnParametersSet() =>
        Leer(BusquedaEnUrl, OrigenEnUrl, EmpresaEnUrl, PlataformaEnUrl, EstadoEnUrl);

    private async Task CargarAsync()
    {
        _cargando = true;
        _error = false;
        try
        {
            _filas = (await Mediator.Send(new ObtenerGestionesAutomaticasQuery())).Filas;
        }
        catch (Exception)
        {
            _error = true;
        }
        finally
        {
            _cargando = false;
        }
    }

    /// <summary>
    /// Pasa a la pantalla lo que dice la URL o un filtro guardado. Un origen o un estado que no existen se ignoran
    /// (sin estado válido, «En curso»), y una Empresa gestionada que no es un identificador, también.
    /// </summary>
    private void Leer(string? busqueda, string? origen, string? empresa, string? plataforma, string? estado)
    {
        _busqueda = busqueda ?? string.Empty;
        _origen = Enum.GetNames<OrigenGestionAutomatica>().Contains(origen) ? origen! : string.Empty;
        _empresa = Guid.TryParse(empresa, out var id) ? id.ToString() : string.Empty;
        _plataforma = plataforma ?? string.Empty;

        if (estado == EstadoTodas)
        {
            _estado = null;
            return;
        }

        var conocidos = SeleccionEstados.Separar(estado).Where(v => Estados.Any(e => e.Estado.ToString() == v)).ToList();
        _estado = conocidos.Count == 0 ? EstadoPorDefecto : string.Join(SeleccionEstados.Separador, conocidos);
    }

    private Task AplicarVistaGuardadaAsync(IReadOnlyDictionary<string, string?> vista)
    {
        Leer(vista.GetValueOrDefault("q"), vista.GetValueOrDefault("origen"), vista.GetValueOrDefault("empresa"),
            vista.GetValueOrDefault("plataforma"), vista.GetValueOrDefault("estado"));
        EscribirUrl();
        return Task.CompletedTask;
    }

    /// <summary>Lo que está en su valor de inicio no se escribe: así «sin parámetros» y «Restablecer vista» son «En curso».</summary>
    private void EscribirUrl() =>
        NavigationManager.ActualizarFiltrosEnUrl(new Dictionary<string, string?>
        {
            ["q"] = _busqueda,
            ["origen"] = _origen,
            ["empresa"] = _empresa,
            ["plataforma"] = _plataforma,
            ["estado"] = _estado switch
            {
                null => EstadoTodas,
                EstadoPorDefecto => null,
                _ => _estado
            }
        });

    private void Buscar(string termino)
    {
        _busqueda = termino;
        EscribirUrl();
    }

    private void FiltrarPorOrigen(string valor)
    {
        _origen = valor;
        EscribirUrl();
    }

    private void FiltrarPorEmpresa(string valor)
    {
        _empresa = valor;
        EscribirUrl();
    }

    private void FiltrarPorPlataforma(string valor)
    {
        _plataforma = valor;
        EscribirUrl();
    }

    private void FiltrarPorEstado(string? valor)
    {
        _estado = string.IsNullOrEmpty(valor) ? null : valor;
        EscribirUrl();
    }

    /// <summary>El estado cuenta como filtro cuando no es el de inicio: «Todas» o «Cerrada» solas también se guardan.</summary>
    private bool HayFiltrosActivos =>
        !string.IsNullOrWhiteSpace(_busqueda) || _origen.Length > 0 || _empresa.Length > 0 || _plataforma.Length > 0
        || _estado != EstadoPorDefecto;

    private void LimpiarFiltros()
    {
        (_busqueda, _origen, _empresa, _plataforma) = (string.Empty, string.Empty, string.Empty, string.Empty);
        _estado = EstadoPorDefecto;
        EscribirUrl();
    }

    /// <summary>Filas con todos los filtros menos el de estado: de aquí salen la tabla y los recuentos de la franja.</summary>
    private List<GestionAutomaticaResumenDto> SinFiltroDeEstado => _filas.Where(Coincide).ToList();

    private List<GestionAutomaticaResumenDto> Visibles
    {
        get
        {
            var marcados = SeleccionEstados.Separar(_estado);
            return SinFiltroDeEstado.Where(f => marcados.Count == 0 || marcados.Contains(f.Estado.ToString())).ToList();
        }
    }

    private Dictionary<string, int> Recuentos =>
        SinFiltroDeEstado.GroupBy(f => f.Estado.ToString()).ToDictionary(g => g.Key, g => g.Count());

    private bool Coincide(GestionAutomaticaResumenDto fila) =>
        (_origen.Length == 0 || fila.Origen.ToString() == _origen)
        && (_empresa.Length == 0 || fila.EmpresaGestionadaId?.ToString() == _empresa)
        && (_plataforma.Length == 0 || fila.Plataformas.Contains(_plataforma))
        && (string.IsNullOrWhiteSpace(_busqueda)
            || Contiene(TituloDe(fila)) || Contiene(fila.EmpresaGestionadaNombre) || fila.Plataformas.Any(Contiene));

    private bool Contiene(string? texto) => TextoDeBusqueda.Contiene(texto, _busqueda.Trim());

    private IReadOnlyList<OpcionFranjaEstado> OpcionesEstado =>
        Estados.Select(e => new OpcionFranjaEstado(
            Textos[e.Clave],
            PresentacionGestionAutomatica.TonoInsignia(PresentacionGestionAutomatica.TonoEstado(e.Estado)),
            e.Estado.ToString())).ToList();

    private IReadOnlyList<OpcionEstado> OpcionesOrigen =>
        Enum.GetValues<OrigenGestionAutomatica>().Select(o => new OpcionEstado(o.ToString(), Textos[ClaveOrigen(o)])).ToList();

    private IReadOnlyList<OpcionEstado> OpcionesEmpresa =>
        ConLaElegida(
            _filas.Where(f => f.EmpresaGestionadaId is not null && f.EmpresaGestionadaNombre is not null)
                .DistinctBy(f => f.EmpresaGestionadaId)
                .OrderBy(f => f.EmpresaGestionadaNombre, StringComparer.CurrentCulture)
                .Select(f => new OpcionEstado(f.EmpresaGestionadaId!.Value.ToString(), f.EmpresaGestionadaNombre!)),
            _empresa, Textos["AutoEmpresaSinGestiones"]);

    private IReadOnlyList<OpcionEstado> OpcionesPlataforma =>
        ConLaElegida(
            _filas.SelectMany(f => f.Plataformas).Distinct().Order(StringComparer.CurrentCulture)
                .Select(p => new OpcionEstado(p, p)),
            _plataforma, _plataforma);

    /// <summary>
    /// Un enlace o un filtro guardado puede pedir una Empresa gestionada o una plataforma que hoy no tiene ninguna
    /// Gestión: se añade a las opciones para que la pastilla y la etiqueta del filtro expliquen la lista vacía.
    /// </summary>
    private static List<OpcionEstado> ConLaElegida(IEnumerable<OpcionEstado> opciones, string elegida, string texto)
    {
        var lista = opciones.ToList();
        if (elegida.Length > 0 && lista.All(o => o.Valor != elegida))
            lista.Add(new OpcionEstado(elegida, texto));
        return lista;
    }

    private string Chip(string claveFiltro, IReadOnlyList<OpcionEstado> opciones, string valor) =>
        Textos["AutoChipFiltro", Textos[claveFiltro].Value, opciones.FirstOrDefault(o => o.Valor == valor)?.Texto ?? valor];

    /// <summary>«Actualizar {tipo} de {titular}» al renovar, «Subir {tipo} de {titular}» al subir (§ 4.1).</summary>
    internal string TituloDe(GestionAutomaticaResumenDto g) =>
        Textos[g.Origen == OrigenGestionAutomatica.RenovacionDocumento ? "AutoTituloRenovacion" : "AutoTituloAlta", g.TipoDocumentoNombre, g.TitularNombre];
}
