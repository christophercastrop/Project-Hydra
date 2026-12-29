using CaeManager.Application.Clientes.Commands.CrearCliente;
using CaeManager.Web.Components.DesignSystem;
using FluentValidation;
using MediatR;
using Microsoft.AspNetCore.Components;

namespace CaeManager.Web.Features.Clientes.Components;

public partial class FormularioRapidoCliente : ComponentBase
{
    private string _razonSocial = string.Empty;
    private string _cif = string.Empty;
    private bool _guardando;
    private string? _mensajeError;
    private string _cnaeAlta = string.Empty;
    private string _prevencionAlta = string.Empty;
    private Dictionary<string, string> _erroresCampo = new();

    [Parameter] public bool Visible { get; set; }
    [Parameter] public EventCallback<bool> VisibleChanged { get; set; }

    /// <summary>Prellena la Razón social con lo que el usuario ya había escrito en el selector que disparó la creación.</summary>
    [Parameter] public string? NombreInicial { get; set; }

    [Parameter] public EventCallback<ClienteCreadoDto> OnCreado { get; set; }

    private readonly InstantaneaFormulario _instantanea = new();
    private bool _visibleAnterior;

    /// <summary>
    /// P1-E2b: si hay algo escrito que se perdería al cerrar este modal. Lo recibe su
    /// ModalFormulario y la pantalla que lo monta para su aviso de navegación.
    /// El nombre traído del selector que disparó la creación no es un cambio.
    /// </summary>
    public bool HayCambiosSinGuardar => Visible && _instantanea.Difiere(ValoresFormulario());

    protected override void OnParametersSet()
    {
        // Solo al abrir (no en cada render mientras está visible): si el usuario
        // borra el campo tras abrir el modal, no queremos que vuelva a rellenarse
        // solo. Al abrir se parte de cero aunque quien lo monta lo cerrara sin pasar
        // por CerrarAsync (salir descartando desde el aviso de la pantalla).
        if (Visible && !_visibleAnterior)
        {
            _razonSocial = string.IsNullOrWhiteSpace(NombreInicial) ? string.Empty : NombreInicial;
            _cif = _cnaeAlta = _prevencionAlta = string.Empty;
            _mensajeError = null;
            _erroresCampo = new Dictionary<string, string>();
            _instantanea.Fijar(ValoresFormulario());
        }

        _visibleAnterior = Visible;
    }

    private object?[] ValoresFormulario() => [_razonSocial, _cif, _cnaeAlta, _prevencionAlta];

    /// <summary>
    /// P1-E2b: se invoca con cada tecla. Teclear aquí solo repinta este modal, y la pantalla
    /// que suma <see cref="HayCambiosSinGuardar"/> a su aviso necesita repintarse también:
    /// el aviso del navegador al recargar o cerrar la pestaña (ConfirmExternalNavigation)
    /// se decide en el render, no al navegar.
    /// </summary>
    [Parameter] public EventCallback OnCambio { get; set; }

    private Task CambiarRazonSocialAsync(string valor)
    {
        _razonSocial = valor;
        _erroresCampo.Remove(nameof(CrearClienteCommand.RazonSocial));
        return OnCambio.InvokeAsync();
    }

    private Task CambiarCifAsync(string valor)
    {
        _cif = valor;
        _erroresCampo.Remove(nameof(CrearClienteCommand.Cif));
        return OnCambio.InvokeAsync();
    }

    private Task CerrarAsync(bool visible)
    {
        if (!visible)
        {
            _razonSocial = string.Empty;
            _cif = _cnaeAlta = _prevencionAlta = string.Empty;
            _mensajeError = null;
            _erroresCampo = new Dictionary<string, string>();
        }

        return VisibleChanged.InvokeAsync(visible);
    }

    private async Task GuardarAsync()
    {
        _guardando = true;
        _mensajeError = null;
        _erroresCampo = new Dictionary<string, string>();

        try
        {
            var comando = new CrearClienteCommand(_razonSocial, _cif, EsCritico: false, Notas: null, _cnaeAlta, _prevencionAlta);
            new CrearClienteCommandValidator().ValidateAndThrow(comando);
            var resultado = await Mediator.Send(comando);
            if (resultado.EsFallido)
            {
                _mensajeError = resultado.Error.Mensaje;
                return;
            }

            var creado = new ClienteCreadoDto(resultado.Valor, _razonSocial);
            await CerrarAsync(false);
            await OnCreado.InvokeAsync(creado);
        }
        catch (ValidationException ex)
        {
            _erroresCampo = ex.Errors.GroupBy(e => e.PropertyName).ToDictionary(g => g.Key, g => g.First().ErrorMessage);
        }
        catch (Exception)
        {
            _mensajeError = "No pudimos guardar los cambios. Intenta nuevamente en unos segundos.";
        }
        finally
        {
            _guardando = false;
        }
    }

    private string? ObtenerError(string campo) => _erroresCampo.GetValueOrDefault(campo);
}

/// <summary>Lo mínimo que un SelectorEntidad necesita tras crear inline: el Id para seleccionarlo y el texto para mostrarlo.</summary>
public record ClienteCreadoDto(Guid Id, string RazonSocial);
