using System.Globalization;
using CaeManager.Application.Configuracion.Commands.ActualizarConfiguracionOperativa;
using CaeManager.Application.Configuracion.Commands.ActualizarParametroSistema;
using CaeManager.Application.Configuracion.Commands.ActualizarPresupuestoIa;
using CaeManager.Application.Configuracion.Queries;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.EncargoDeAdministracion.Recursos;
using CaeManager.Web.Services;
using FluentValidation;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Localization;

namespace CaeManager.Web.Features.Configuracion.Components;

public partial class ParametrosSistemaPanel : ComponentBase
{
    [CascadingParameter] private Task<AuthenticationState>? EstadoAutenticacion { get; set; }
    [Inject] private IStringLocalizer<TextosEncargoAdministracion> TextosEncargo { get; set; } = default!;

    private bool _cargando = true;
    private bool _errorCarga;
    private bool _guardando;

    private string _umbralAmbarDias = string.Empty;
    private string _toleranciaMensualDias = string.Empty;
    private string _umbralRojoDias = string.Empty;
    private string? _mensajeErrorFormulario;
    private Dictionary<string, string> _erroresCampo = new();

    private bool _guardandoOperativa;
    private string _horaInicioJornada = string.Empty;
    private string _horaFinJornada = string.Empty;
    private string _horasJornadaMensualGestor = string.Empty;
    private bool _medicionTiempoActiva;
    private string _segundosInactividadPausa = string.Empty;
    private bool _excluirFueraDeJornadaEnMetricas;
    private string? _mensajeErrorOperativa;
    private Dictionary<string, string> _erroresCampoOperativa = new();

    private bool _guardandoPresupuestoIa;
    private string _presupuestoMensualIaUsd = string.Empty;
    private string? _mensajeErrorPresupuestoIa;

    /// <summary>
    /// Quien administra por Encargo de administración no pleno (decisión D-8, 2026-10-08) no fija
    /// el presupuesto de IA: <c>ActualizarPresupuestoIaCommand</c> está entre los actos excluidos y la
    /// tarjeta no se le ofrece. Con encargo pleno (decisión de Chris, 2026-10-15) sí. La barrera es la de Application; esto evita ofrecer lo que falla.
    /// </summary>
    private bool _presupuestoIaReservado;

    protected override async Task OnInitializedAsync()
    {
        // El estado de autenticación del circuito ya está resuelto: se asigna antes del primer render.
        if (EstadoAutenticacion is not null)
            _presupuestoIaReservado = PaginasExcluidasDelEncargo.RigenLasExclusiones((await EstadoAutenticacion).User);
        await CargarAsync();
    }

    private async Task CargarAsync()
    {
        _cargando = true;
        _errorCarga = false;
        StateHasChanged();

        try
        {
            var parametros = await Mediator.Send(new ObtenerParametroSistemaQuery());
            _umbralAmbarDias = parametros.UmbralAmbarDias.ToString();
            _toleranciaMensualDias = parametros.ToleranciaMensualDias.ToString(CultureInfo.CurrentCulture);
            _umbralRojoDias = parametros.UmbralRojoDias.ToString();
            _horaInicioJornada = parametros.HoraInicioJornada.ToString("HH:mm");
            _horaFinJornada = parametros.HoraFinJornada.ToString("HH:mm");
            _horasJornadaMensualGestor = parametros.HorasJornadaMensualGestor.ToString();
            _medicionTiempoActiva = parametros.MedicionTiempoActiva;
            _segundosInactividadPausa = parametros.SegundosInactividadPausa.ToString();
            _excluirFueraDeJornadaEnMetricas = parametros.ExcluirFueraDeJornadaEnMetricas;
            // Un campo numérico entrega y admite siempre punto decimal, sea cual sea el idioma: con coma se vería vacío.
            _presupuestoMensualIaUsd = parametros.PresupuestoMensualIaUsd?.ToString("F2", CultureInfo.InvariantCulture) ?? string.Empty;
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

    private async Task GuardarAsync()
    {
        _guardando = true;
        _mensajeErrorFormulario = null;
        _erroresCampo = new Dictionary<string, string>();
        StateHasChanged();

        try
        {
            var umbralAmbar = int.TryParse(_umbralAmbarDias, out var a) ? a : 0;
            var umbralRojo = int.TryParse(_umbralRojoDias, out var r) ? r : 0;

            var tolerancia = int.TryParse(_toleranciaMensualDias, out var dias) ? dias : 0;
            var resultado = await Mediator.Send(new ActualizarParametroSistemaCommand(umbralAmbar, umbralRojo, tolerancia));

            if (resultado.EsFallido)
            {
                _mensajeErrorFormulario = resultado.Error.Mensaje;
                return;
            }

            ToastService.Mostrar(Textos["ToastUmbralesActualizados"], TonoToast.Exito);
        }
        catch (ValidationException ex)
        {
            _erroresCampo = ex.Errors
                .GroupBy(e => e.PropertyName)
                .ToDictionary(g => g.Key, g => g.Key == nameof(ActualizarParametroSistemaCommand.ToleranciaMensualDias)
                    ? Textos["ToleranciaMensualInvalida"].Value
                    : g.First().ErrorMessage);
        }
        catch (Exception)
        {
            _mensajeErrorFormulario = Textos["ErrorGuardarCambios"];
        }
        finally
        {
            _guardando = false;
        }
    }

    private async Task GuardarOperativaAsync()
    {
        _guardandoOperativa = true;
        _mensajeErrorOperativa = null;
        _erroresCampoOperativa = new Dictionary<string, string>();
        StateHasChanged();

        try
        {
            if (!TimeOnly.TryParse(_horaInicioJornada, out var horaInicio) || !TimeOnly.TryParse(_horaFinJornada, out var horaFin))
            {
                _mensajeErrorOperativa = Textos["ErrorFormatoHoras"];
                return;
            }

            var resultado = await Mediator.Send(new ActualizarConfiguracionOperativaCommand(
                horaInicio,
                horaFin,
                int.TryParse(_horasJornadaMensualGestor, out var horasMes) ? horasMes : 0,
                _medicionTiempoActiva,
                int.TryParse(_segundosInactividadPausa, out var segundos) ? segundos : 0,
                _excluirFueraDeJornadaEnMetricas));

            if (resultado.EsFallido)
            {
                _mensajeErrorOperativa = resultado.Error.Mensaje;
                return;
            }

            ToastService.Mostrar(Textos["ToastOperativaActualizada"], TonoToast.Exito);
        }
        catch (ValidationException ex)
        {
            _erroresCampoOperativa = ex.Errors
                .GroupBy(e => e.PropertyName)
                .ToDictionary(g => g.Key, g => g.First().ErrorMessage);
        }
        catch (Exception)
        {
            _mensajeErrorOperativa = Textos["ErrorGuardarCambios"];
        }
        finally
        {
            _guardandoOperativa = false;
        }
    }

    private async Task GuardarPresupuestoIaAsync()
    {
        _guardandoPresupuestoIa = true;
        _mensajeErrorPresupuestoIa = null;
        StateHasChanged();

        try
        {
            // Campo vacío = sin presupuesto configurado (desactiva el aviso), no "0 USD".
            decimal? presupuesto = null;
            if (!string.IsNullOrWhiteSpace(_presupuestoMensualIaUsd))
            {
                // Sin separador de millares: una coma suelta no convierte 100,50 en 10050.
                if (!decimal.TryParse(_presupuestoMensualIaUsd,
                        NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent,
                        CultureInfo.InvariantCulture, out var valor))
                {
                    _mensajeErrorPresupuestoIa = Textos["ErrorPresupuestoNoNumerico"];
                    return;
                }

                presupuesto = valor;
            }

            var resultado = await Mediator.Send(new ActualizarPresupuestoIaCommand(presupuesto));

            if (resultado.EsFallido)
            {
                _mensajeErrorPresupuestoIa = resultado.Error.Mensaje;
                return;
            }

            ToastService.Mostrar(Textos["ToastPresupuestoActualizado"], TonoToast.Exito);
        }
        catch (ValidationException ex)
        {
            _mensajeErrorPresupuestoIa = ex.Errors.First().ErrorMessage;
        }
        catch (Exception)
        {
            _mensajeErrorPresupuestoIa = Textos["ErrorGuardarCambios"];
        }
        finally
        {
            _guardandoPresupuestoIa = false;
        }
    }

    private string? ObtenerError(string campo) => _erroresCampo.GetValueOrDefault(campo);

    private string? ObtenerErrorOperativa(string campo) => _erroresCampoOperativa.GetValueOrDefault(campo);
}
