using CaeManager.Application.Common;
using CaeManager.Application.Inbound.AccesoFisico.PlantillasCredencial;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Web.Components.DesignSystem;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;

namespace CaeManager.Web.Features.Inbound.Configuracion.DisenoCarne;

/// <summary>
/// Elegir el color del carné. La autoridad es la de <see cref="ObtenerPlantillaCredencialQuery"/> y la de
/// <see cref="CambiarColorCarneCommand"/>: sin capacidad o sin alcance de todos los Centros, la pantalla queda en solo lectura.
/// </summary>
public partial class ColorDelCarne
{
    private static readonly ColorCarne[] Colores = Enum.GetValues<ColorCarne>();

    [Inject] private IMediator Mediator { get; set; } = default!;
    [Inject] private ToastService ToastService { get; set; } = default!;
    [CascadingParameter] private Task<AuthenticationState>? EstadoAutenticacion { get; set; }

    private PlantillaCredencialDto? _plantilla;
    private ColorCarne _color;
    private string? _error;
    private bool _cargando = true;
    private bool _leyendo;
    private bool _errorCarga;
    private bool _guardando;
    private bool _conflicto;
    private bool _puedeEscribir;
    private bool _sinPermiso;

    private bool SoloLectura => _sinPermiso || !_puedeEscribir;

    private string NombreDe(ColorCarne color) => Textos[$"Color{color}"].Value;

    protected override async Task OnInitializedAsync()
    {
        _puedeEscribir = await SoloConEscritura.PuedeEscribirAsync(EstadoAutenticacion);
        await CargarAsync();
    }

    private async Task CargarAsync()
    {
        // La lectura y el guardado comparten el DbContext del circuito: nunca dos a la vez.
        if (_leyendo) return;
        _leyendo = _cargando = true;
        _errorCarga = false;
        _error = null;
        try
        {
            _plantilla = await Mediator.Send(new ObtenerPlantillaCredencialQuery());
            _color = _plantilla?.Color ?? ColorCarne.Azul;
            _conflicto = false;
        }
        catch (Exception)
        {
            _plantilla = null;
            _errorCarga = true;
        }
        finally
        {
            _leyendo = _cargando = false;
        }
    }

    private void Elegir(ColorCarne color)
    {
        if (!SoloLectura && !_guardando) _color = color;
    }

    private async Task GuardarAsync()
    {
        if (_plantilla is null || SoloLectura || _guardando || _leyendo || _conflicto) return;

        _guardando = true;
        _error = null;
        try
        {
            var resultado = await Mediator.Send(new CambiarColorCarneCommand(_color, _plantilla.Version));
            if (resultado.EsExitoso)
            {
                ToastService.Mostrar(Textos["Guardado"], TonoToast.Exito);
                // La versión guardada solo la da la lectura; sin ella, el siguiente cambio saldría como conflicto.
                await CargarAsync();
                return;
            }

            if (resultado.Error.Codigo == PlantillaCredencialErrores.SinAlcance.Codigo
                || resultado.Error.Codigo == AutorizacionInboundErrores.SinCapacidad.Codigo)
            {
                _sinPermiso = true;
                _color = _plantilla.Color;
            }
            else if (resultado.Error.Codigo == PlantillaCredencialErrores.Conflicto.Codigo
                     || resultado.Error.Codigo == ConcurrenciaOptimista.CodigoConflicto)
            {
                _conflicto = true;
                _error = Textos["Conflicto"];
            }
            else
            {
                _error = Textos["ErrorGuardar"];
            }
        }
        catch (Exception)
        {
            _error = Textos["ErrorGuardar"];
        }
        finally
        {
            _guardando = false;
        }
    }
}
