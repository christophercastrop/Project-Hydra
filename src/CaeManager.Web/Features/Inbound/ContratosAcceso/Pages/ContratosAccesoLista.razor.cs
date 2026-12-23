using CaeManager.Application.Inbound.ContratosAcceso.Queries;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratosAcceso;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Components.Workspace;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Components;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Recursos;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Servicios;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Localization;

namespace CaeManager.Web.Features.Inbound.ContratosAcceso.Pages;

/// <summary>
/// El índice incluye las razones sociales visibles y solo el CIF de la Empresa contratista principal visible.
/// Solo se piden los contratos completos y la actividad de la página resultante.
/// </summary>
public partial class ContratosAccesoLista
{
    private const string PendienteVence = "vence";
    private const string AgruparPorCentro = "centro";
    private const string AgruparPorEmpresa = "empresa";

    [Inject] private IMediator Mediator { get; set; } = default!;
    [Inject] private ResolutorContratosAcceso Resolutor { get; set; } = default!;
    [Inject] private IActividadDeContratoAcceso Actividad { get; set; } = default!;
    [Inject] private NavigationManager Navegacion { get; set; } = default!;
    [Inject] private ToastService ToastService { get; set; } = default!;
    [Inject] private ContextWorkspaceService WorkspaceService { get; set; } = default!;

    [CascadingParameter] private Task<AuthenticationState>? EstadoAutenticacion { get; set; }

    private bool _puedeEscribir;
    private InformeCumplimientoContrato? _informe;
    private IReadOnlyList<ContratoAccesoFila> _todas = [];
    private HashSet<Guid>? _proximosAVencer;
    private IReadOnlyDictionary<Guid, ActividadDeContrato> _actividad = new Dictionary<Guid, ActividadDeContrato>();
    private IReadOnlyList<ContratoAccesoFila> _visibles = [];
    private IReadOnlyDictionary<string, int> _recuentos = new Dictionary<string, int>();
    private IReadOnlyList<OpcionEstado> _opcionesCentro = [];
    private IReadOnlyList<OpcionEstado> _opcionesTipo = [];
    private IReadOnlyList<OpcionEstado> _opcionesPendiente = [];
    private IReadOnlyList<OpcionFranjaEstado> _opcionesEstado = [];
    private DateOnly _hoy = CaeManager.Domain.Common.DiaDeNegocio.Hoy();

    private TaskCompletionSource? _actualizacion;
    private bool _indiceDisponible;
    private bool _errorCarga;
    private string _busqueda = string.Empty;
    private string _centro = string.Empty;
    private string _tipo = string.Empty;
    private string _pendiente = string.Empty;
    private string? _estado;
    private int _numeroPagina = 1;
    private int _tamanoPagina = 20;
    private string? _agruparPor;
    private IReadOnlyList<OpcionAgrupar> _opcionesAgrupar = [];
    private readonly GruposAbiertos _gruposAbiertos = new();
    // La agrupación con la que se cortó la página pintada: mientras carga la siguiente, las cabeceras no cuentan la anterior.
    private string? _agruparPorDePagina;
    private IReadOnlySet<string> _centrosHomonimos = new HashSet<string>();

    private ContratoAccesoFila? _renovando;
    private bool _altaVisible;
    private ContratoAccesoFila? _origenAlta;

    private bool HayFiltrosActivos =>
        !string.IsNullOrWhiteSpace(_busqueda) || _centro.Length > 0 || _tipo.Length > 0 || _pendiente.Length > 0
        || !string.IsNullOrWhiteSpace(_estado);

    private int TamanoEfectivo => AgrupacionDeLista.TamanoPedido(_agruparPor is not null, _tamanoPagina);
    private int TotalPaginas => Math.Max(1, (int)Math.Ceiling(_visibles.Count / (double)TamanoEfectivo));

    private IReadOnlyList<ContratoAccesoFila> Pagina { get; set; } = [];
    private bool _paginaPendiente;
    private bool _indicePendiente;

    protected override async Task OnInitializedAsync()
    {
        WorkspaceService.OnCambio += AlCambiarVistaRapida;
        _puedeEscribir = await SoloConEscritura.PuedeEscribirAsync(EstadoAutenticacion);
        _opcionesEstado = ContratoAccesoUi.Franja(Textos);
        _opcionesTipo = Enum.GetValues<TipoContratoAcceso>()
            .Select(t => new OpcionEstado(t.ToString(), Textos[ContratoAccesoUi.ClaveTipo(t)].Value)).ToList();
        _opcionesPendiente = [new OpcionEstado(PendienteVence, Textos["PendienteVence"].Value)];
        _opcionesAgrupar =
        [
            new OpcionAgrupar(AgruparPorCentro, Textos["ColCentro"].Value),
            new OpcionAgrupar(AgruparPorEmpresa, Textos["ColEmpresa"].Value),
        ];
        await CargarAsync();
    }

    // El marco lleva el rótulo genérico: la razón social solo la enseña el panel, mientras el contrato se puede consultar.
    private Task AbrirVistaRapidaAsync(ContratoAccesoFila fila) => WorkspaceService.AbrirAsync(
        EntidadWorkspace.ContratoAcceso, fila.Contrato.Id, Textos["Kicker"].Value, "informacion");

    private string ClaseFila(Guid contratoId) =>
        WorkspaceService.FrameActual is { Tipo: EntidadWorkspace.ContratoAcceso } abierto && abierto.EntidadId == contratoId
            ? "fila-pulsable fila-enfocada" : "fila-pulsable";

    private void AlCambiarVistaRapida() => _ = InvokeAsync(StateHasChanged);

    public void Dispose() => WorkspaceService.OnCambio -= AlCambiarVistaRapida;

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
                    await CargarIndiceAsync();
                    _indiceDisponible = true;
                }
                var agrupacion = _agruparPor;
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
                _actividad = await Actividad.ObtenerAsync(pagina.Select(f => f.Contrato.Id).ToList());
                Pagina = pagina;
                _agruparPorDePagina = agrupacion;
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

    private async Task<IReadOnlyList<ContratoAccesoFila>?> LeerPaginaAsync()
    {
        if (_pendiente == PendienteVence && _proximosAVencer is null && _todas.Count > 0)
            _proximosAVencer = (await Mediator.Send(new ObtenerContratosAccesoQuery(SoloProximosAVencer: true)
            { SoloIndice = true })).Select(c => c.Id).ToHashSet();
        Recalcular();
        var filas = _visibles.Skip((_numeroPagina - 1) * TamanoEfectivo).Take(TamanoEfectivo).ToList();
        var pagina = await Resolutor.CompletarPaginaAsync(filas);
        // El resolutor conserva el orden. SequenceEqual detecta también las filas que han desaparecido.
        return pagina.Select(f => f.Contrato.Version).SequenceEqual(filas.Select(f => f.Contrato.Version))
            ? pagina : null;
    }

    private async Task CargarIndiceAsync()
    {
        _hoy = CaeManager.Domain.Common.DiaDeNegocio.Hoy();
        var contratos = await Mediator.Send(new ObtenerContratosAccesoQuery { SoloIndice = true });
        _proximosAVencer = null;
        _todas = await Resolutor.ResolverAsync(contratos, incluirEmpresasParaBusqueda: true);
        _centrosHomonimos = _todas.Where(f => f.CentroNombre is not null)
            .GroupBy(f => f.CentroNombre!, StringComparer.CurrentCultureIgnoreCase)
            .Where(g => g.Select(f => f.Contrato.CentroId).Distinct().Skip(1).Any())
            .Select(g => g.Key)
            .ToHashSet(StringComparer.CurrentCultureIgnoreCase);
        _opcionesCentro = _todas
            .Where(f => f.CentroNombre is not null)
            .GroupBy(f => f.Contrato.CentroId)
            .Select(g => new OpcionEstado(g.Key.ToString(), g.First().CentroNombre!))
            .OrderBy(o => o.Texto, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    // Filtros, orden y recuentos. Los recuentos de la franja no aplican el filtro de estado: cada cifra dice cuántos
    // contratos quedarían al marcar solo ese estado.
    private void Recalcular()
    {
        var sinEstado = _todas.Where(CumpleBusqueda).Where(CumpleCentro).Where(CumpleTipo).Where(CumplePendiente).ToList();
        _recuentos = sinEstado.GroupBy(f => f.Contrato.Estado.ToString()).ToDictionary(g => g.Key, g => g.Count());

        var estados = SeleccionEstados.Separar(_estado);
        _visibles = sinEstado
            .Where(f => estados.Count == 0 || estados.Contains(f.Contrato.Estado.ToString()))
            .OrderBy(f => ContratoAccesoUi.RangoDeOrden(f.Contrato.Estado))
            .ThenBy(f => f.Contrato.FechaFin ?? DateOnly.MaxValue)
            .ThenBy(f => f.EmpresaNombre, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        // OrderBy es estable: dentro de cada grupo se conserva el orden de la lista.
        if (_agruparPor is not null)
            _visibles = _visibles.OrderBy(f => NombreDeGrupo(f, _agruparPor), StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(f => ClaveDeGrupo(f, _agruparPor), StringComparer.Ordinal)
                .ToList();
        _numeroPagina = Math.Min(_numeroPagina, TotalPaginas);
    }

    // Las incidencias no van en la pastilla genérica «con incidencias»: la cabecera las dice una a una (ResumenDeGrupo).
    private IEnumerable<FilaDeGrupo<ContratoAccesoFila>> FilasConGrupo() => GruposDeLista.Agrupar(
        Pagina, _agruparPorDePagina is not null,
        f => ClaveDeGrupo(f, _agruparPorDePagina),
        (_, f) => NombreDeGrupo(f, _agruparPorDePagina),
        _ => false,
        _gruposAbiertos);

    // Lo que cada fila marca en ámbar o en rojo, contado por estado.
    private IReadOnlyList<ResumenEstadoGrupo> ResumenDeGrupo(string clave)
    {
        var contratos = Pagina.Where(f => ClaveDeGrupo(f, _agruparPorDePagina) == clave).Select(f => f.Contrato).ToList();
        var lineas = new List<ResumenEstadoGrupo>(4);
        Anotar(EstadoContratoAcceso.Rechazado, "GrupoUnRechazado", "GrupoVariosRechazados");
        Anotar(EstadoContratoAcceso.PendienteDeConfirmar, "GrupoUnPorConfirmar", "GrupoVariosPorConfirmar");
        Anotar(EstadoContratoAcceso.Suspendido, "GrupoUnSuspendido", "GrupoVariosSuspendidos");
        Anadir(contratos.Count(c => c.Estado == EstadoContratoAcceso.Activo && c.VencidoSinCierre),
            TonoBadge.Advertencia, "GrupoUnFinSuperado", "GrupoVariosFinSuperado");
        return lineas;

        void Anotar(EstadoContratoAcceso estado, string claveUno, string claveVarios) =>
            Anadir(contratos.Count(c => c.Estado == estado), ContratoAccesoUi.Tono(estado), claveUno, claveVarios);

        void Anadir(int cuantos, TonoBadge tono, string claveUno, string claveVarios)
        {
            if (cuantos > 0)
                lineas.Add(new ResumenEstadoGrupo(tono, Textos[cuantos == 1 ? claveUno : claveVarios, cuantos].Value));
        }
    }

    private static string ClaveDeGrupo(ContratoAccesoFila f, string? agrupacion) =>
        agrupacion == AgruparPorCentro ? f.Contrato.CentroId.ToString() : f.Contrato.EmpresaContratistaId.ToString();

    // Dos Centros pueden llamarse igual: su cabecera añade el Cliente para distinguirlos.
    private string NombreDeGrupo(ContratoAccesoFila f, string? agrupacion)
    {
        if (agrupacion != AgruparPorCentro)
            return f.EmpresaNombre ?? Textos["EmpresaNoDisponible"].Value;
        if (f.CentroNombre is not { } centro)
            return Textos["CentroNoDisponible"].Value;
        return _centrosHomonimos.Contains(centro) && f.ClienteNombre is { } cliente ? $"{centro} · {cliente}" : centro;
    }

    private Task CambiarAgrupacion(string? clave)
    {
        _gruposAbiertos.PlegarTodos();
        return Cambiar(() => _agruparPor = clave);
    }

    private bool CumpleBusqueda(ContratoAccesoFila f) =>
        string.IsNullOrWhiteSpace(_busqueda)
        || Contiene(f.CentroNombre)
        || f.EmpresasParaBusqueda.Any(e => Contiene(e.RazonSocial) || Contiene(e.Cif));

    private bool Contiene(string? texto) =>
        texto?.Contains(_busqueda.Trim(), StringComparison.CurrentCultureIgnoreCase) == true;

    private bool CumpleCentro(ContratoAccesoFila f) => _centro.Length == 0 || f.Contrato.CentroId.ToString() == _centro;

    private bool CumpleTipo(ContratoAccesoFila f) => _tipo.Length == 0 || f.Contrato.Tipo?.ToString() == _tipo;

    private bool CumplePendiente(ContratoAccesoFila f) =>
        _pendiente != PendienteVence || _proximosAVencer?.Contains(f.Contrato.Id) == true;

    private static ContratoAccesoVista Vista(ContratoAccesoDto c) => new(c.Estado, c.FechaInicio, c.FechaFin, c.FechaCierreReal);

    private string VigenciaDe(ContratoAccesoDto c) => ContratoAccesoUi.Vigencia(Vista(c), _hoy, Textos);

    // Estado de la fila (EstadoFila): lo correcto, un contrato Activo que sigue en su fin contratado, va sin pastilla; el resto lleva
    // la pastilla de siempre. Solo usa los datos que la fila ya recibe: sin consultas ni campos nuevos.
    private static bool EsCorrecto(ContratoAccesoDto c) => c.Estado == EstadoContratoAcceso.Activo && !c.VencidoSinCierre;

    // Un Activo que ya pasó su fin contratado sin cerrarlo pide acción (renovarlo o finalizarlo): sale en ámbar, como el Suspendido.
    private static TonoBadge TonoDelEstado(ContratoAccesoDto c) =>
        c.Estado == EstadoContratoAcceso.Activo && c.VencidoSinCierre ? TonoBadge.Advertencia : ContratoAccesoUi.Tono(c.Estado);

    // El motivo dice lo que el rótulo no dice y nunca lo repite. Sin dato en la fila (por qué se suspendió, canceló o rechazó),
    // no hay motivo.
    private string? MotivoDelEstado(ContratoAccesoDto c) => c.Estado switch
    {
        EstadoContratoAcceso.PendienteDeConfirmar => Textos[c.Vinculado ? "EstadoMotivoEsperaContratista" : "VincSinVincular"].Value,
        EstadoContratoAcceso.Activo or EstadoContratoAcceso.Suspendido when c.VencidoSinCierre => Textos["EstadoMotivoFinSuperado"].Value,
        _ => null,
    };

    private Task BuscarAsync(string texto) => Cambiar(() => _busqueda = texto ?? string.Empty);

    private Task CambiarCentro(string valor) => Cambiar(() => _centro = valor);

    private Task CambiarTipo(string valor) => Cambiar(() => _tipo = valor);

    private Task CambiarPendiente(string valor) => Cambiar(() => _pendiente = valor);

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
        _centro = _tipo = _pendiente = string.Empty;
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

    private Task AlternarInformeAsync() => _informe?.AlternarAsync() ?? Task.CompletedTask;

    private void AbrirRenovar(ContratoAccesoFila fila) => _renovando = fila;

    // Editar condiciones solo vale en un contrato Pendiente de confirmar o Activo (FijarCondicionesContratoAccesoCommand).
    private static bool PuedeEditar(ContratoAccesoDto c) => c.Estado is EstadoContratoAcceso.PendienteDeConfirmar or EstadoContratoAcceso.Activo;

    // Renovar mueve la fecha de fin: un Activo o Suspendido con fin contratado.
    private static bool PuedeRenovar(ContratoAccesoDto c) => c.Estado is EstadoContratoAcceso.Activo or EstadoContratoAcceso.Suspendido && c.FechaFin is not null;

    // Tras un error del comando (típicamente un conflicto de versión) se vuelve a leer la lista y el diálogo sigue con la Version vigente.
    private async Task RefrescarTrasFalloAsync()
    {
        var id = _renovando?.Contrato.Id;
        await CargarAsync();
        if (id is { } contratoId && _todas.FirstOrDefault(f => f.Contrato.Id == contratoId) is { } vigente)
            _renovando = vigente;
    }

    private void CerrarRenovar(bool visible)
    {
        if (!visible)
            _renovando = null;
    }

    private async Task RenovadoAsync(DateOnly nuevaFecha)
    {
        ToastService.Mostrar(Textos["ToastRenovado", ContratoAccesoUi.Fecha(nuevaFecha)], TonoToast.Exito);
        _renovando = null;
        await CargarAsync();
    }

    // La Vista rápida taparía el cajón del alta: se cierra antes.
    private async Task AbrirAltaAsync(ContratoAccesoFila? origen)
    {
        await WorkspaceService.CerrarAsync();
        _origenAlta = origen;
        _altaVisible = true;
    }

    private void CerrarAlta(bool visible)
    {
        if (!visible)
            _altaVisible = false;
    }

    private Task AltaCreadaAsync(Guid id) => AltaAgrupadaCreadaAsync(1);

    private async Task AltaAgrupadaCreadaAsync(int cantidad)
    {
        _altaVisible = false;
        ToastService.Mostrar(cantidad == 1 ? Textos["ToastAlta"] : Textos["ToastAltaAgrupada", cantidad], TonoToast.Exito);
        await CargarAsync();
    }
}
