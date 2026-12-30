using CaeManager.Application.Inbound.ContratosAcceso.Queries;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratosAcceso;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Components.Layout;
using CaeManager.Web.Components.Workspace;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Recursos;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Servicios;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Localization;

namespace CaeManager.Web.Features.Inbound.ContratosAcceso.Pages;

/// <summary>
/// Una fila por contrato: el contrato general de un Centro junta a sus Empresas contratistas. El índice incluye las razones
/// sociales visibles y solo el CIF de la Empresa contratista principal visible; los contratos completos se piden por página.
/// </summary>
public partial class ContratosAccesoLista
{
    [Inject] private IMediator Mediator { get; set; } = default!;
    [Inject] private ILineaInboundVigente Linea { get; set; } = default!;
    [Inject] private ResolutorContratosAcceso Resolutor { get; set; } = default!;
    [Inject] private ToastService ToastService { get; set; } = default!;
    [Inject] private ContextWorkspaceService WorkspaceService { get; set; } = default!;
    [CascadingParameter] private Task<AuthenticationState>? EstadoAutenticacion { get; set; }

    /// <summary>Viene del botón «Dar de alta contrato» de otra pantalla: abre el alta al cargar, solo a quien puede escribir.</summary>
    [SupplyParameterFromQuery(Name = "alta")] public bool? Alta { get; set; }

    private IReadOnlyList<ContratoAccesoGrupo> _todos = [];
    private IReadOnlyList<ContratoAccesoGrupo> _visibles = [];
    private IReadOnlyDictionary<string, int> _recuentos = new Dictionary<string, int>();
    private int _totalSinEstado;
    private IReadOnlyList<OpcionEstado> _opcionesEmpresa = [];
    private IReadOnlyList<OpcionEstado> _opcionesCentro = [];
    private IReadOnlyList<OpcionEstado> _opcionesTipo = [];
    private IReadOnlyList<OpcionFranjaEstado> _opcionesEstado = [];
    private DateOnly _hoy = CaeManager.Domain.Common.DiaDeNegocio.Hoy();

    private TaskCompletionSource? _actualizacion;
    private bool _indiceDisponible;
    private bool _errorCarga;
    private string _busqueda = string.Empty;
    private string _empresa = string.Empty;
    private string _centro = string.Empty;
    private string _tipo = string.Empty;
    private string? _estado;
    private int _numeroPagina = 1;
    private int _tamanoPagina = 20;

    private bool _puedeEscribir;
    private bool _informeVisible;
    private bool _altaVisible;

    private FiltroContratosAcceso Filtro => new(_busqueda, _empresa, _centro, _tipo, _estado);
    private bool HayFiltrosActivos => Filtro.Activo;

    private IReadOnlyDictionary<string, string?> CriteriosExportar => new Dictionary<string, string?>
    {
        ["q"] = _busqueda,
        ["empresa"] = _empresa,
        ["centro"] = _centro,
        ["tipo"] = _tipo,
        ["estado"] = _estado,
    };

    // La franja solo ofrece los estados que tienen contratos, y siempre el que esté marcado.
    private IReadOnlyList<OpcionFranjaEstado> OpcionesEstadoConFilas
    {
        get
        {
            var marcados = SeleccionEstados.Separar(_estado);
            return _opcionesEstado.Where(o => o.Valores.Any(v => _recuentos.ContainsKey(v) || marcados.Contains(v))).ToList();
        }
    }

    private int TotalPaginas => Math.Max(1, (int)Math.Ceiling(_visibles.Count / (double)_tamanoPagina));

    private IReadOnlyList<ContratoAccesoGrupo> Pagina { get; set; } = [];
    // La pantalla ya no está: lo que termine después no abre nada sobre la siguiente.
    private bool _cerrada;
    private bool _paginaPendiente;
    private bool _indicePendiente;

    protected override async Task OnInitializedAsync()
    {
        WorkspaceService.OnCambio += AlCambiarVistaRapida;
        WorkspaceService.OnEntidadGuardada += AlGuardarEntidad;
        _opcionesEstado = ContratoAccesoUi.Franja(Textos);
        _opcionesTipo = Enum.GetValues<TipoContratoAcceso>()
            .Select(t => new OpcionEstado(t.ToString(), Textos[ContratoAccesoUi.ClaveTipo(t)].Value)).ToList();
        await CargarAsync();
        if (Alta == true && _puedeEscribir)
            await AbrirAltaAsync();
    }

    // El marco lleva el rótulo genérico: la razón social solo la enseña el panel, mientras el contrato se puede consultar.
    private Task AbrirVistaRapidaAsync(ContratoAccesoGrupo grupo) => WorkspaceService.AbrirAsync(
        EntidadWorkspace.ContratoAcceso, grupo.Contrato.Id, Textos["Kicker"].Value, "informacion");

    private string ClaseFila(ContratoAccesoGrupo grupo, string? motivo)
    {
        var clase = grupo.Contrato.EstaAbierto && motivo is not null ? "fila-pulsable fila-tintada-aviso" : "fila-pulsable";
        return WorkspaceService.FrameActual is { Tipo: EntidadWorkspace.ContratoAcceso } abierto && grupo.Filas.Any(f => f.Contrato.Id == abierto.EntidadId)
            ? $"{clase} fila-enfocada" : clase;
    }

    private void AlCambiarVistaRapida() => _ = InvokeAsync(StateHasChanged);

    // Lo guardado en la Vista rápida (por ejemplo, vincular el contrato) puede cambiar su estado y los recuentos de la franja.
    private void AlGuardarEntidad(EntidadWorkspace tipo, Guid id)
    {
        if (tipo != EntidadWorkspace.ContratoAcceso)
            return;
        _ = InvokeAsync(async () =>
        {
            await CargarAsync();
            StateHasChanged();
        });
    }

    public void Dispose()
    {
        _cerrada = true;
        WorkspaceService.OnCambio -= AlCambiarVistaRapida;
        WorkspaceService.OnEntidadGuardada -= AlGuardarEntidad;
    }

    private Task CargarAsync() => ActualizarAsync(recargarIndice: true);

    private async Task ActualizarAsync(bool recargarIndice = false)
    {
        // Una recarga tras guardar también debe esperar si el circuito está leyendo otra página.
        _indicePendiente |= recargarIndice;
        if (_actualizacion is { } enCurso)
        {
            _paginaPendiente = true;
            await enCurso.Task;
            return;
        }
        var actualizacion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _actualizacion = actualizacion;
        _errorCarga = false;
        try
        {
            do
            {
                _paginaPendiente = false;
                if (_indicePendiente)
                {
                    _indicePendiente = false;
                    _indiceDisponible = false;
                    _puedeEscribir = await SoloConEscritura.PuedeEscribirAsync(EstadoAutenticacion)
                        && !await Linea.ConfiguracionRetiradaAsync();
                    await CargarIndiceAsync();
                    _indiceDisponible = true;
                }
                var pagina = await LeerPaginaAsync();
                if (pagina is null && !_indicePendiente)
                {
                    // Si vuelve a cambiar entre lecturas, se ofrece el reintento manual.
                    await CargarIndiceAsync();
                    if (_paginaPendiente)
                        continue;
                    pagina = await LeerPaginaAsync();
                }
                if (_paginaPendiente)
                    continue;

                if (pagina is null)
                {
                    _errorCarga = true;
                    return;
                }
                Pagina = pagina;
            } while (_paginaPendiente);
        }
        catch (Exception)
        {
            _errorCarga = true;
        }
        finally
        {
            _actualizacion = null;
            actualizacion.SetResult();
        }
    }

    private async Task<IReadOnlyList<ContratoAccesoGrupo>?> LeerPaginaAsync()
    {
        Recalcular();
        var filas = _visibles.Skip((_numeroPagina - 1) * _tamanoPagina).Take(_tamanoPagina).SelectMany(g => g.Filas).ToList();
        var pagina = await Resolutor.CompletarPaginaAsync(filas);
        // El resolutor conserva el orden. SequenceEqual detecta también las filas que han desaparecido.
        return pagina.Select(f => f.Contrato.Version).SequenceEqual(filas.Select(f => f.Contrato.Version))
            ? ListadoContratosAcceso.Agrupar(pagina) : null;
    }

    private async Task CargarIndiceAsync()
    {
        _hoy = CaeManager.Domain.Common.DiaDeNegocio.Hoy();
        _todos = ListadoContratosAcceso.Agrupar(await ListadoContratosAcceso.LeerIndiceAsync(Mediator, Resolutor));
        _opcionesEmpresa = Opciones(_todos.SelectMany(g => g.Empresas), f => f.Contrato.EmpresaContratistaId, f => f.EmpresaNombre);
        _opcionesCentro = Opciones(_todos.Select(g => g.Principal), f => f.Contrato.CentroId, f => f.CentroNombre);

        static IReadOnlyList<OpcionEstado> Opciones(
            IEnumerable<ContratoAccesoFila> filas, Func<ContratoAccesoFila, Guid> id, Func<ContratoAccesoFila, string?> nombre) =>
            filas.Where(f => nombre(f) is not null)
                .DistinctBy(id)
                .Select(f => new OpcionEstado(id(f).ToString(), nombre(f)!))
                .OrderBy(o => o.Texto, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
    }

    // Los recuentos de la franja no aplican el filtro de estado: cada cifra dice cuántos contratos quedarían al marcar solo ese.
    // Un contrato general con Empresas contratistas en estados distintos cuenta en cada uno, y una sola vez en el total.
    private void Recalcular()
    {
        var sinEstado = ListadoContratosAcceso.FiltrarSinEstado(_todos, Filtro, Textos);
        _recuentos = sinEstado.SelectMany(g => g.Estados).GroupBy(e => e.ToString()).ToDictionary(g => g.Key, g => g.Count());
        _totalSinEstado = sinEstado.Count;
        _visibles = ListadoContratosAcceso.FiltrarPorEstadoYOrdenar(sinEstado, _estado);
        _numeroPagina = Math.Min(_numeroPagina, TotalPaginas);
    }
    private static ContratoAccesoVista Vista(ContratoAccesoDto c) => new(c.Estado, c.InicioComun, c.FinComun, c.FechaCierreReal);

    private string VigenciaDe(ContratoAccesoDto c) => ContratoAccesoUi.Vigencia(Vista(c), _hoy, Textos);

    private Task BuscarAsync(string texto) => Cambiar(() => _busqueda = texto ?? string.Empty);

    private Task CambiarEmpresa(string valor) => Cambiar(() => _empresa = valor);

    private Task CambiarCentro(string valor) => Cambiar(() => _centro = valor);

    private Task CambiarTipo(string valor) => Cambiar(() => _tipo = valor);

    private Task CambiarEstado(string? valor) => Cambiar(() => _estado = valor);

    private Task Cambiar(Action cambio)
    {
        cambio();
        _numeroPagina = 1;
        return ActualizarAsync();
    }

    private Task LimpiarFiltrosAsync()
    {
        _busqueda = string.Empty;
        _empresa = _centro = _tipo = string.Empty;
        _estado = null;
        _numeroPagina = 1;
        return ActualizarAsync();
    }

    private Task CambiarPagina(int pagina)
    {
        _numeroPagina = pagina;
        return ActualizarAsync();
    }

    private Task CambiarTamanoPagina(int tamano) => Cambiar(() => _tamanoPagina = tamano);

    // La Vista rápida taparía el cajón del alta: se cierra antes.
    private async Task AbrirAltaAsync()
    {
        if (!_puedeEscribir || await Linea.ConfiguracionRetiradaAsync())
            return;
        await WorkspaceService.CerrarAsync();
        _altaVisible = true;
    }

    private void CerrarAlta(bool visible)
    {
        if (!visible)
            _altaVisible = false;
    }

    // Con un solo contrato se abre su Vista rápida, donde se da el paso que le falta: vincularlo con la Empresa contratista.
    private async Task AltaCreadaAsync(Guid id)
    {
        await AltaAgrupadaCreadaAsync(1);
        if (!_cerrada)
            await WorkspaceService.AbrirVistaRapidaDeContratoAsync(id, Textos);
    }

    private async Task AltaAgrupadaCreadaAsync(int cantidad)
    {
        _altaVisible = false;
        ToastService.Mostrar(cantidad == 1 ? Textos["ToastAlta"] : Textos["ToastAltaAgrupada", cantidad], TonoToast.Exito);
        await CargarAsync();
    }
}
