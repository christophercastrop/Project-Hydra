using CaeManager.Domain.Common;
using CaeManager.Application.Alertas;
using CaeManager.Application.Asignaciones.Commands.CrearAsignaciones;
using CaeManager.Application.Asignaciones.Queries.ObtenerDocumentosFaltantesParaAsignacion;
using CaeManager.Application.Centros.Queries.ObtenerCentrosParaSelector;
using CaeManager.Application.Trabajadores.Queries.ObtenerTrabajadoresParaSelector;
using CaeManager.Web.Components.DesignSystem;
using FluentValidation;
using MediatR;
using Microsoft.AspNetCore.Components;

namespace CaeManager.Web.Features.Centros.Components;

public partial class DrawerAsignacionMasiva : ComponentBase
{
    /// <summary>Se dispara tras guardar con éxito — el host decide qué refrescar (una fila, la lista completa).</summary>
    [Parameter] public EventCallback OnGuardado { get; set; }

    private static readonly IReadOnlyList<PestanaDefinicion> _pestanas =
    [
        new("Lista", "Lista"),
        new("Matriz", "Matriz")
    ];

    private bool _visible;
    private string _vista = "Lista";
    private IReadOnlyList<TrabajadorSelectorDto> _trabajadoresDisponibles = [];
    private IReadOnlyList<CentroSelectorDto> _centrosDisponibles = [];
    private readonly HashSet<Guid> _trabajadorIdsSeleccionados = [];
    private readonly HashSet<Guid> _centroIdsSeleccionados = [];
    private readonly HashSet<(Guid TrabajadorId, Guid CentroId)> _celdasExcluidas = [];
    private string _fechaAlta = string.Empty;
    private bool _guardando;
    private string? _mensajeError;
    private IReadOnlyList<DocumentoFaltanteDto> _documentosFaltantes = [];
    private int _versionPreflight;
    private bool _comprobandoFaltantes;
    private string? _errorComprobacion;
    private readonly InstantaneaFormulario _instantanea = new();

    /// <summary>
    /// P1-E2b: si el alta tiene algo que se perdería al salir o al cerrar el drawer con la X,
    /// Escape o el fondo: la fecha, los trabajadores y centros marcados o las celdas de la
    /// matriz, comparados con cómo se abrió. La fecha de hoy y los centros que la pantalla
    /// ya traía marcados no son un cambio.
    /// </summary>
    private bool HayCambiosSinGuardar => _visible && _instantanea.Difiere(ValoresFormulario());

    private object?[] ValoresFormulario() =>
        [_fechaAlta, _trabajadorIdsSeleccionados, _centroIdsSeleccionados, _celdasExcluidas];

    private IReadOnlyList<ElementoSeleccionable> _trabajadoresComoOpciones =>
        EtiquetasSelectorTrabajador.Construir(_trabajadoresDisponibles, empleadorSiempre: true)
            .Select(e => new ElementoSeleccionable(e.Id, e.Texto)).ToList();

    private IReadOnlyList<ElementoSeleccionable> _centrosComoOpciones =>
        _centrosDisponibles.Select(c => new ElementoSeleccionable(c.Id, $"{c.Nombre} ({c.ClienteRazonSocial})")).ToList();

    private IReadOnlyList<ElementoSeleccionable> _trabajadoresSeleccionadosOrdenados =>
        _trabajadoresComoOpciones.Where(t => _trabajadorIdsSeleccionados.Contains(t.Id))
            .OrderBy(t => t.Nombre).ToList();

    private IReadOnlyList<CentroSelectorDto> _centrosSeleccionadosOrdenados =>
        _centrosDisponibles.Where(c => _centroIdsSeleccionados.Contains(c.Id))
            .OrderBy(c => c.Nombre).ToList();

    /// <summary>
    /// <paramref name="centroIdsPreseleccionados"/> cubre las dos entradas:
    /// un único CentroId desde "+ Asignar trabajador" dentro de un Centro, o
    /// varios desde "Asignar a varios centros" con Selección múltiple en la
    /// lista — la matriz no se recorta después: el gestor puede seguir
    /// añadiendo trabajadores o centros libremente (Project-Hydra-Negocio/tecnico/docs/ux-audit/PLAN-EJECUCION-UX.md § 0.1).
    /// </summary>
    public async Task AbrirAsync(
        IReadOnlyCollection<Guid>? centroIdsPreseleccionados = null, IReadOnlySet<Guid>? trabajadoresYaAsignados = null)
    {
        // Los ya asignados son los del único Centro con el que se abre (Centro 360); con varios Centros, o sin dato, no se marca ninguno.
        _centroAnfitrion = centroIdsPreseleccionados is { Count: 1 } && trabajadoresYaAsignados is { Count: > 0 }
            ? centroIdsPreseleccionados.Single()
            : null;
        _yaAsignadosAlAnfitrion = _centroAnfitrion is null ? new HashSet<Guid>() : trabajadoresYaAsignados!.ToHashSet();

        _trabajadoresDisponibles = await Mediator.Send(new ObtenerTrabajadoresParaSelectorQuery(AlcanceSelectorTrabajadores.BaseGeneralDelTenant));
        _centrosDisponibles = await Mediator.Send(new ObtenerCentrosParaSelectorQuery());

        _vista = "Lista";
        _trabajadorIdsSeleccionados.Clear();
        _centroIdsSeleccionados.Clear();
        if (centroIdsPreseleccionados is not null)
        {
            var idsDisponibles = _centrosDisponibles.Select(c => c.Id).ToHashSet();
            foreach (var centroId in centroIdsPreseleccionados.Where(idsDisponibles.Contains))
                _centroIdsSeleccionados.Add(centroId);
        }
        _celdasExcluidas.Clear();
        _versionPreflight++;
        _comprobandoFaltantes = false;
        _errorComprobacion = null;
        _documentosFaltantes = [];
        _fechaAlta = DiaDeNegocio.Hoy().ToString("yyyy-MM-dd");
        _mensajeError = null;
        _visible = true;
        _instantanea.Fijar(ValoresFormulario());
        StateHasChanged();
    }

    private Guid? _centroAnfitrion;
    private HashSet<Guid> _yaAsignadosAlAnfitrion = [];

    /// <summary>
    /// Los Trabajadores que ya están asignados al Centro desde el que se abrió, mientras ese sea el único Centro marcado: se ven
    /// marcados y no se pueden tocar. Si el gestor añade otro Centro, ya no hay nada que bloquear (la combinación con el Centro
    /// anfitrión se omite sola como «ya activa»).
    /// </summary>
    private IReadOnlySet<Guid> _trabajadoresBloqueados =>
        _centroAnfitrion is { } anfitrion && _centroIdsSeleccionados.Count == 1 && _centroIdsSeleccionados.Contains(anfitrion)
            ? _yaAsignadosAlAnfitrion
            : new HashSet<Guid>();

    /// <summary>
    /// El aviso habla de lo que se va a crear: quita las parejas (Trabajador, Centro anfitrión) que ya estaban asignadas, para que no se
    /// mezclen con las nuevas.
    /// </summary>
    private bool EsParejaNueva(DocumentoFaltanteDto faltante) =>
        !(faltante.CentroId == _centroAnfitrion && _yaAsignadosAlAnfitrion.Contains(faltante.TrabajadorId));

    private Task MarcarTrabajadoresAsync(IReadOnlyList<Guid> ids)
    {
        if (_guardando) return Task.CompletedTask;
        _trabajadorIdsSeleccionados.UnionWith(ids.Except(_trabajadoresBloqueados));
        return ActualizarPreflightAsync();
    }

    private Task MarcarCentrosAsync(IReadOnlyList<Guid> ids)
    {
        if (_guardando) return Task.CompletedTask;
        _centroIdsSeleccionados.UnionWith(ids);
        return ActualizarTrasCambiarCentrosAsync();
    }

    private async Task AlternarTrabajadorAsync(Guid trabajadorId, bool marcado)
    {
        if (_guardando || (marcado && _trabajadoresBloqueados.Contains(trabajadorId)))
            return;

        if (marcado)
            _trabajadorIdsSeleccionados.Add(trabajadorId);
        else
        {
            _trabajadorIdsSeleccionados.Remove(trabajadorId);
            _celdasExcluidas.RemoveWhere(c => c.TrabajadorId == trabajadorId);
        }

        await ActualizarPreflightAsync();
    }

    private async Task AlternarCentroAsync(Guid centroId, bool marcado)
    {
        if (_guardando) return;
        if (marcado)
            _centroIdsSeleccionados.Add(centroId);
        else
        {
            _centroIdsSeleccionados.Remove(centroId);
            _celdasExcluidas.RemoveWhere(c => c.CentroId == centroId);
        }

        await ActualizarTrasCambiarCentrosAsync();
    }

    private Task ActualizarTrasCambiarCentrosAsync()
    {
        // Tanto una casilla como una página filtrada pueden dejar marcado solo el Centro anfitrión.
        // Los Trabajadores ya asignados allí vuelven a quedar bloqueados y no se envían como altas.
        _trabajadorIdsSeleccionados.RemoveWhere(_trabajadoresBloqueados.Contains);
        return ActualizarPreflightAsync();
    }

    private void AlternarCeldaMatriz(Guid trabajadorId, Guid centroId, bool incluida)
    {
        if (_guardando) return;
        if (incluida)
            _celdasExcluidas.Remove((trabajadorId, centroId));
        else
            _celdasExcluidas.Add((trabajadorId, centroId));
    }

    private async Task ActualizarPreflightAsync()
    {
        var version = ++_versionPreflight;
        _errorComprobacion = null;
        _documentosFaltantes = [];
        _comprobandoFaltantes = _trabajadorIdsSeleccionados.Count > 0 && _centroIdsSeleccionados.Count > 0;
        if (!_comprobandoFaltantes)
            return;

        // Solo la última selección puede cambiar el aviso o desbloquear el guardado, incluso si falla la lectura.
        try
        {
            var faltantes = await Mediator.Send(new ObtenerDocumentosFaltantesParaAsignacionQuery(
                _trabajadorIdsSeleccionados.ToList(), _centroIdsSeleccionados.ToList()));
            if (version == _versionPreflight)
                _documentosFaltantes = faltantes.Where(EsParejaNueva).ToList();
        }
        catch (Exception)
        {
            if (version == _versionPreflight)
                _errorComprobacion = Textos["AsignacionComprobacionFallida"].Value;
        }
        finally
        {
            if (version == _versionPreflight)
                _comprobandoFaltantes = false;
        }
    }

    private async Task GuardarAsync()
    {
        if (_guardando || _comprobandoFaltantes || _errorComprobacion is not null) return;
        _guardando = true;
        _mensajeError = null;

        try
        {
            if (_trabajadorIdsSeleccionados.Count == 0)
            {
                _mensajeError = "Selecciona al menos un trabajador.";
                return;
            }

            if (_centroIdsSeleccionados.Count == 0)
            {
                _mensajeError = "Selecciona al menos un centro.";
                return;
            }

            if (!DateOnly.TryParse(_fechaAlta, out var fechaAlta))
            {
                _mensajeError = "Introduce una fecha de alta válida.";
                return;
            }

            var creadas = 0;
            var yaActivas = 0;
            var errores = new List<string>();

            if (_celdasExcluidas.Count == 0)
            {
                var resultado = await Mediator.Send(new CrearAsignacionesCommand(
                    _trabajadorIdsSeleccionados.ToList(), _centroIdsSeleccionados.ToList(), fechaAlta));

                if (resultado.EsFallido)
                {
                    _mensajeError = resultado.Error.Mensaje;
                    return;
                }

                creadas = resultado.Valor.Creadas;
                yaActivas = resultado.Valor.YaActivas;
                errores.AddRange(resultado.Valor.Errores);
            }
            else
            {
                foreach (var centroId in _centroIdsSeleccionados)
                {
                    var trabajadorIdsParaCentro = _trabajadorIdsSeleccionados
                        .Where(t => !_celdasExcluidas.Contains((t, centroId)))
                        .ToList();

                    if (trabajadorIdsParaCentro.Count == 0) continue;

                    var resultado = await Mediator.Send(new CrearAsignacionesCommand(trabajadorIdsParaCentro, [centroId], fechaAlta));

                    if (resultado.EsFallido)
                    {
                        _mensajeError = resultado.Error.Mensaje;
                        return;
                    }

                    creadas += resultado.Valor.Creadas;
                    yaActivas += resultado.Valor.YaActivas;
                    errores.AddRange(resultado.Valor.Errores);
                }
            }

            var resumen = $"{creadas} asignación(es) creada(s)" + (yaActivas > 0 ? $", {yaActivas} ya estaban activas." : ".");
            ToastService.Mostrar(resumen, errores.Count > 0 ? TonoToast.Advertencia : TonoToast.Exito);
            foreach (var error in errores)
                ToastService.Mostrar(error, TonoToast.Advertencia);

            _visible = false;
            if (OnGuardado.HasDelegate)
                await OnGuardado.InvokeAsync();
        }
        catch (ValidationException)
        {
            _mensajeError = "Revisa los datos introducidos.";
        }
        catch (Exception)
        {
            _mensajeError = "No pudimos guardar los cambios. Intenta nuevamente en unos segundos.";
        }
        finally
        {
            _guardando = false;
            StateHasChanged();
        }
    }
}
