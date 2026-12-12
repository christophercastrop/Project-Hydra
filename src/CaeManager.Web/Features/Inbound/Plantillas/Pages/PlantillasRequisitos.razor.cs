using CaeManager.Application.Inbound.Requisitos.Commands.RetirarPlantillaRequisitos;
using CaeManager.Application.Inbound.Requisitos.Queries;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Application.Common;
using CaeManager.Web.Services;
using CaeManager.Web.Features.Inbound.Plantillas.Recursos;
using CaeManager.Web.Features.Inbound.Plantillas.Servicios;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Localization;

namespace CaeManager.Web.Features.Inbound.Plantillas.Pages;

/// <summary>Una plantilla del listado con el nombre de su Actividad, riesgo, Centro o Cliente empresarial (nulo si no se ve).</summary>
public sealed record FilaPlantilla(PlantillaRequisitosResumenDto Plantilla, string? Referencia);

/// <summary>
/// Listado de plantillas de requisitos (tarjeta 17 de Inbound) con el panel de requisitos de la elegida. Lecturas:
/// <see cref="ObtenerPlantillasRequisitosQuery"/> (paginada en el servidor, aquí se piden todas las páginas) y
/// <see cref="ObtenerPlantillaRequisitosPorIdQuery"/> al elegir. La autoridad es la de la Query y la de cada Command.
/// </summary>
public partial class PlantillasRequisitos
{
    [Inject] private IMediator Mediator { get; set; } = default!;
    [Inject] private ResolutorPlantillasRequisitos Resolutor { get; set; } = default!;
    [Inject] private IUsoDePlantillasRequisitos Uso { get; set; } = default!;
    [Inject] private ToastService ToastService { get; set; } = default!;

    // Las lecturas comparten el DbContext del circuito: se hacen de una en una (las del listado, el detalle y, en la pantalla de requisitos, también la búsqueda y el guardado del panel).
    private readonly SerieDeLecturas _serie = new();
    private IReadOnlyList<FilaPlantilla> _todas = [];
    private IReadOnlyList<FilaPlantilla> _visibles = [];
    private IReadOnlyDictionary<Guid, int> _usos = new Dictionary<Guid, int>();
    private IReadOnlyDictionary<string, int> _recuentos = new Dictionary<string, int>();
    private IReadOnlyList<OpcionFranjaEstado> _opcionesNivel = [];
    private ReferenciasPlantillas _refs = new(
        new Dictionary<Guid, string>(), new Dictionary<Guid, string>(), new Dictionary<Guid, string>(),
        new Dictionary<Guid, string>(), new Dictionary<Guid, Application.TiposDocumento.Queries.ObtenerTiposDocumento.TipoDocumentoListaDto>());

    private bool _cargando = true;
    private bool _errorCarga;
    private string _busqueda = string.Empty;
    private string? _niveles;
    private Guid? _seleccion;

    private PlantillaRequisitosDto? _detalle;
    private bool _cargandoDetalle;
    private bool _errorDetalle;

    private readonly Dictionary<TipoPlantillaRequisitos, IReadOnlyDictionary<Guid, string>> _opcionesAlta = [];
    private bool _altaVisible;
    private bool PuedeCrear => !_cargando && !_errorCarga && _opcionesAlta.Count > 0;
    private bool _retirando;
    private bool _enProgreso;
    private string? _errorRetirar;

    private bool HayFiltrosActivos => !string.IsNullOrWhiteSpace(_busqueda) || !string.IsNullOrWhiteSpace(_niveles);

    private FilaPlantilla? SeleccionVisible =>
        _visibles.FirstOrDefault(f => f.Plantilla.Id == _seleccion) ?? _visibles.FirstOrDefault();

    private IReadOnlyList<RequisitoPlantillaDto> RequisitosActivos =>
        _detalle?.Requisitos.Where(r => r.Activo).ToList() ?? [];

    protected override async Task OnInitializedAsync()
    {
        _opcionesNivel = PlantillaRequisitosUi.Niveles
            .Select(n => new OpcionFranjaEstado(Textos[PlantillaRequisitosUi.ClaveNivel(n)].Value, TonoBadge.Neutro, n.ToString()))
            .ToList();
        await CargarAsync();
    }

    private async Task CargarAsync()
    {
        _cargando = true;
        _errorCarga = false;
        try
        {
            using (await _serie.TomarAsync(CancellationToken.None))
            {
                var resumenes = new List<PlantillaRequisitosResumenDto>();
                AltasPlantillasRequisitos? altas = null;
                for (var pagina = 1; ; pagina++)
                {
                    var resultado = await Mediator.Send(new ObtenerPlantillasRequisitosQuery(Pagina: pagina, TamanoPagina: 100));
                    if (pagina == 1) altas = resultado.Altas;
                    resumenes.AddRange(resultado.Elementos);
                    if (resultado.Elementos.Count == 0 || resumenes.Count >= resultado.TotalElementos)
                        break;
                }

                _refs = await Resolutor.CargarAsync();
                // Un Cliente empresarial de la cartera sin Centros visibles también se nombra: lo trae la Query del alta.
                if (altas is { ClientesEmpresariales.Count: > 0 })
                    _refs = _refs with { Clientes = altas.ClientesEmpresariales.Concat(_refs.Clientes)
                        .GroupBy(c => c.Key).ToDictionary(g => g.Key, g => g.First().Value) };
                PrepararAlta(altas);
                _todas = resumenes.Select(p => new FilaPlantilla(p, _refs.NombreDe(p.Tipo, p.ReferenciaId)))
                    .OrderBy(f => f.Plantilla.Tipo)
                    .ThenBy(f => NombreDe(f), StringComparer.CurrentCultureIgnoreCase)
                    .ToList();
                _usos = await Uso.ContratosPorPlantillaAsync(resumenes);
            }

            Recalcular();
            await CargarDetalleAsync();
        }
        catch (Exception)
        {
            _errorCarga = true;
        }
        finally
        {
            _cargando = false;
        }
    }

    private void Recalcular()
    {
        var sinNivel = _todas.Where(CumpleBusqueda).ToList();
        _recuentos = sinNivel.GroupBy(f => f.Plantilla.Tipo.ToString()).ToDictionary(g => g.Key, g => g.Count());
        var niveles = SeleccionEstados.Separar(_niveles);
        _visibles = sinNivel.Where(f => niveles.Count == 0 || niveles.Contains(f.Plantilla.Tipo.ToString())).ToList();
    }

    private bool CumpleBusqueda(FilaPlantilla f) =>
        string.IsNullOrWhiteSpace(_busqueda)
        || NombreDe(f).Contains(_busqueda.Trim(), StringComparison.CurrentCultureIgnoreCase);

    // Las exigencias del Cliente empresarial se nombran por él; el resto, por su Actividad, riesgo o Centro.
    internal string NombreDe(FilaPlantilla f) => f.Plantilla.Tipo == TipoPlantillaRequisitos.ExigenciasClienteEmpresarial
        ? Textos["NombreExigencias", f.Referencia ?? Textos["ReferenciaNoDisponible"].Value].Value
        : f.Referencia ?? Textos["ReferenciaNoDisponible"].Value;

    private string NombreRequisito(RequisitoPlantillaDto r) =>
        _refs.Tipos.TryGetValue(r.TipoDocumentoId, out var tipo) ? tipo.Nombre : Textos["RequisitoNoDisponible"].Value;

    private static string ClaveExplicacion(TipoPlantillaRequisitos tipo) => tipo switch
    {
        TipoPlantillaRequisitos.PorActividad => "ExplicaActividad",
        TipoPlantillaRequisitos.PorRiesgo => "ExplicaRiesgo",
        TipoPlantillaRequisitos.DeCentro => "ExplicaCentro",
        _ => "ExplicaExigencia",
    };

    private Task Buscar(string texto)
    {
        _busqueda = texto ?? string.Empty;
        Recalcular();
        return CargarDetalleAsync();
    }

    private Task CambiarNiveles(string? valor)
    {
        _niveles = valor;
        Recalcular();
        return CargarDetalleAsync();
    }

    private async Task ElegirAsync(Guid id)
    {
        _seleccion = id;
        await CargarDetalleAsync();
    }

    private async Task CargarDetalleAsync()
    {
        var elegida = SeleccionVisible;
        if (elegida is null)
        {
            _detalle = null;
            return;
        }

        if (_detalle?.Id == elegida.Plantilla.Id && !_errorDetalle)
            return;

        _cargandoDetalle = true;
        _errorDetalle = false;
        _detalle = null;
        try
        {
            PlantillaRequisitosDto? leido;
            using (await _serie.TomarAsync(CancellationToken.None))
                leido = await Mediator.Send(new ObtenerPlantillaRequisitosPorIdQuery(elegida.Plantilla.Id));
            // Una respuesta tardía de otra plantilla ya no vale: se descarta.
            if (SeleccionVisible?.Plantilla.Id != elegida.Plantilla.Id)
                return;
            _detalle = leido;
            _errorDetalle = _detalle is null;
        }
        catch (Exception)
        {
            _errorDetalle = true;
        }
        finally
        {
            _cargandoDetalle = false;
        }
    }

    private void PrepararAlta(AltasPlantillasRequisitos? altas)
    {
        _opcionesAlta.Clear();
        if (altas is null) return;
        if (altas.PorActividadORiesgo)
        {
            _opcionesAlta[TipoPlantillaRequisitos.PorActividad] = _refs.Actividades;
            _opcionesAlta[TipoPlantillaRequisitos.PorRiesgo] = _refs.Riesgos;
        }
        var centros = _refs.Centros.Where(o => altas.Centros is null || altas.Centros.Contains(o.Key))
            .ToDictionary(o => o.Key, o => o.Value);
        if (centros.Count > 0) _opcionesAlta[TipoPlantillaRequisitos.DeCentro] = centros;
        // Los Clientes empresariales vienen ya resueltos por la Query, con el predicado del Command: no salen de los Centros.
        if (altas.ClientesEmpresariales.Count > 0)
            _opcionesAlta[TipoPlantillaRequisitos.ExigenciasClienteEmpresarial] = altas.ClientesEmpresariales;
    }

    private void CerrarAlta(bool visible)
    {
        if (!visible)
            _altaVisible = false;
    }

    private async Task AltaCreadaAsync(Guid id)
    {
        _altaVisible = false;
        _seleccion = id;
        _detalle = null;
        ToastService.Mostrar(Textos["ToastAlta"], TonoToast.Exito);
        await CargarAsync();
    }

    private void CerrarRetirar(bool visible)
    {
        if (visible)
            return;
        _retirando = false;
        _errorRetirar = null;
    }

    private async Task RetirarAsync()
    {
        if (_detalle is not { Activa: true, PuedeEditar: true } || _detalle.Id != SeleccionVisible?.Plantilla.Id)
        {
            _errorRetirar = Textos["ErrorDetalleDetalle"];
            return;
        }

        _enProgreso = true;
        _errorRetirar = null;
        try
        {
            var resultado = await Mediator.Send(new RetirarPlantillaRequisitosCommand(_detalle.Id, _detalle.Version));
            if (!resultado.EsExitoso && resultado.Error.Codigo != ConcurrenciaOptimista.CodigoConflicto)
            {
                // Cualquier otro error se queda dentro del diálogo: nada cambió y el usuario puede reintentar o cancelar.
                _errorRetirar = resultado.Error.Mensaje;
                return;
            }

            if (!resultado.EsExitoso)
            {
                // Un conflicto de versión: se relee y se cierra el diálogo para no reconfirmar a ciegas.
                _retirando = false;
                _errorRetirar = null;
                ToastService.Mostrar(resultado.Error.Mensaje, TonoToast.Error);
                _detalle = null;
                await CargarDetalleAsync();
                return;
            }

            _retirando = false;
            _seleccion = null;
            _detalle = null;
            ToastService.Mostrar(Textos["ToastRetirada"], TonoToast.Exito);
            await CargarAsync();
        }
        catch (Exception)
        {
            _errorRetirar = Textos["ErrorGuardar"];
        }
        finally
        {
            _enProgreso = false;
        }
    }
}
