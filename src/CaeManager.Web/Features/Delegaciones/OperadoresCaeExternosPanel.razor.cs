using CaeManager.Application.Common;
using CaeManager.Application.Tenants;
using CaeManager.Application.Tenants.Commands.CrearOperadorCaeExterno;
using CaeManager.Application.Tenants.Commands.CrearTenantPropietarioDeOperadorCaeExterno;
using CaeManager.Application.Tenants.Queries.ObtenerOperadoresCaeExternos;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Delegaciones.Recursos;
using FluentValidation;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Localization;

namespace CaeManager.Web.Features.Delegaciones;

public partial class OperadoresCaeExternosPanel : ComponentBase, IDisposable
{
    private enum ModalActivo { Ninguno, Operador, TenantPropietario }

    [Inject] private CaeManager.Web.Services.EnlacesPublicos EnlacesPublicos { get; set; } = default!;
    [Inject] private IMediator Mediator { get; set; } = default!;
    [Inject] private ToastService ToastService { get; set; } = default!;
    [Inject] private ILogger<OperadoresCaeExternosPanel> Logger { get; set; } = default!;
    [Inject] private NavigationManager Navegacion { get; set; } = default!;
    [Inject] private IStringLocalizer<TextosAutorizarOperadorCaeExterno> TextosAutorizar { get; set; } = default!;

    private readonly CancellationTokenSource _ciclo = new();
    private IReadOnlyList<OperadorCaeExternoDto> _operadores = [];
    private bool _cargando = true;
    private bool _error;
    private bool _desechado;

    private ModalActivo _modal = ModalActivo.Ninguno;
    private OperadorCaeExternoDto? _operadorDestino;
    private string _nombre = string.Empty;
    private string _emailAdministrador = string.Empty;
    private string _nombreAdministrador = string.Empty;
    private bool _enCurso;
    private string? _errorFormulario;

    private string TituloModal => _modal is ModalActivo.Operador ? "Nuevo Operador CAE externo" : "Nuevo Tenant propietario";
    private string EtiquetaNombre => _modal is ModalActivo.Operador ? "Nombre del Operador CAE externo" : "Nombre del Tenant propietario";
    private string PlaceholderNombre => _modal is ModalActivo.Operador ? "ArcoSPA" : "Laboratorios Dexter";

    /// <summary>
    /// Preselección del incremento 1b: el Administrador del Tenant propietario abre
    /// este enlace en su propia organización y decide. El enlace no lleva ni escribe
    /// nada más que el Id del Operador CAE externo; generarlo no crea ninguna fila.
    /// </summary>
    private string EnlaceDeAutorizacion(OperadorCaeExternoDto operador) =>
        Navegacion.ToAbsoluteUri($"delegaciones?autorizar={operador.TenantId}").ToString();

    private const int MinutosCaducidadActivacion = CaeManager.Web.Services.EnlacesPublicos.MinutosCaducidadActivacion;

    /// <summary>
    /// El alta recién hecha y el enlace con el que su primer Administrador establece la contraseña.
    /// Vive solo mientras el modal está abierto: el token no se guarda en ningún otro sitio.
    /// </summary>
    private sealed record ActivacionPrimerAdministrador(
        string NombreOperador, string NombreAdministrador, string EmailAdministrador, string Enlace);

    private ActivacionPrimerAdministrador? _activacion;

    /// <summary>
    /// La misma forma de URL que el enlace de activación de /usuarios: el token de un solo uso de
    /// Identity, ya codificado por Application, sobre la página que sabe consumirlo.
    /// </summary>
    private string? EnlaceActivacion(Guid usuarioId, string tokenCodificado) =>
        EnlacesPublicos.Activacion(usuarioId, tokenCodificado, Navegacion.BaseUri);

    /// <summary>
    /// Se comprueba ANTES de crear nada: el token de activación solo existe en la respuesta
    /// del alta, así que sin base pública no hay enlace que entregar y el alta no debe hacerse.
    /// </summary>
    private bool HayBasePublica => EnlacesPublicos.ObtenerBase(Navegacion.BaseUri) is not null;

    protected override Task OnInitializedAsync() => CargarAsync();

    private async Task CargarAsync()
    {
        _cargando = true;
        _error = false;
        try
        {
            var operadores = await Mediator.Send(new ObtenerOperadoresCaeExternosQuery(), _ciclo.Token);
            if (_desechado) return;
            _operadores = operadores;
        }
        catch (OperationCanceledException) when (_ciclo.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (_desechado) return;
            Logger.LogError("Error al cargar los Operadores CAE externos. {Diagnostico}", DiagnosticoExcepcion.Describir(ex));
            _error = true;
        }
        finally
        {
            if (!_desechado) _cargando = false;
        }
    }

    private void AbrirNuevoOperador() => AbrirModal(ModalActivo.Operador, null);

    private void AbrirNuevoTenant(OperadorCaeExternoDto operador) => AbrirModal(ModalActivo.TenantPropietario, operador);

    private void AbrirModal(ModalActivo modal, OperadorCaeExternoDto? operador)
    {
        if (_enCurso) return;
        _modal = modal;
        _operadorDestino = operador;
        _nombre = string.Empty;
        _emailAdministrador = string.Empty;
        _nombreAdministrador = string.Empty;
        _errorFormulario = null;
    }

    /// <summary>
    /// P1-E2b: el modal abre siempre con los campos vacíos, así que hay algo que perder en
    /// cuanto se ha escrito un nombre de Operador CAE externo o de Tenant propietario, o el
    /// correo o el nombre del primer Administrador. Lo lee ModalFormulario (su guardián
    /// y su aviso de navegación); cerrado (también tras crear) nunca.
    /// </summary>
    private bool HayCambiosSinGuardar => _modal is not ModalActivo.Ninguno
        && (!string.IsNullOrWhiteSpace(_nombre)
            || !string.IsNullOrWhiteSpace(_emailAdministrador)
            || !string.IsNullOrWhiteSpace(_nombreAdministrador));

    private void CerrarModal(bool visible)
    {
        if (!visible && !_enCurso) _modal = ModalActivo.Ninguno;
    }

    private async Task ConfirmarAsync()
    {
        if (_enCurso || _modal is ModalActivo.Ninguno) return;

        _enCurso = true;
        _errorFormulario = null;
        StateHasChanged();
        try
        {
            if (_modal is ModalActivo.Operador)
            {
                // La base pública se resuelve ANTES del alta: sin ella no hay enlace que
                // entregar y no se crea nada (el token solo existe en la respuesta del alta).
                if (!HayBasePublica)
                {
                    _errorFormulario = TextosAutorizar["AltaSinUrlPublica"];
                    return;
                }

                // El formulario sigue editable mientras se crea: el resumen dice lo que se envió.
                var comando = new CrearOperadorCaeExternoCommand(_nombre, _emailAdministrador, _nombreAdministrador);
                var alta = await Mediator.Send(comando);
                if (_desechado) return;

                if (alta.EsFallido)
                {
                    var codigo = alta.Error.Codigo;
                    if (codigo == ContextoAltaTenant.FueraDeOrigen.Codigo)
                        _errorFormulario = TextosAutorizar["AltaFueraDeOrigen"].Value;
                    else if (codigo == ContextoAltaTenant.SinDobleFactor.Codigo)
                        _errorFormulario = TextosAutorizar["AltaDobleFactor"].Value;
                    else if (codigo == ContextoAltaTenant.TotpNoVerificado.Codigo)
                        _errorFormulario = TextosAutorizar["AltaTotp"].Value;
                    else
                        _errorFormulario = alta.Error.Mensaje;
                    return;
                }

                // El enlace sale del token que devuelve la propia alta: no se pide después,
                // porque no hay otro Command que lo genere para un Tenant sin Administrador.
                var enlace = EnlaceActivacion(alta.Valor.PrimerAdministradorUsuarioId, alta.Valor.TokenActivacion);
                if (enlace is null)
                {
                    _errorFormulario = TextosAutorizar["AltaSinUrlPublica"];
                    return;
                }
                _activacion = new ActivacionPrimerAdministrador(
                    comando.NombreTenantOperador.Trim(),
                    comando.NombrePrimerAdministrador.Trim(),
                    comando.EmailPrimerAdministrador.Trim(),
                    enlace);
                ToastService.Mostrar("Operador CAE externo creado.", TonoToast.Exito);
            }
            else
            {
                var resultado = await Mediator.Send(
                    new CrearTenantPropietarioDeOperadorCaeExternoCommand(_operadorDestino!.TenantId, _nombre));
                if (_desechado) return;

                if (resultado.EsFallido)
                {
                    _errorFormulario = resultado.Error.Codigo == ContextoAltaTenant.FueraDeOrigen.Codigo
                        ? TextosAutorizar["AltaFueraDeOrigen"].Value : resultado.Error.Mensaje;
                    return;
                }

                ToastService.Mostrar("Tenant propietario creado y operado por el Operador.", TonoToast.Exito);
            }

            _modal = ModalActivo.Ninguno;
            await CargarAsync();
        }
        catch (ValidationException ex)
        {
            if (!_desechado) _errorFormulario = string.Join(" ", ex.Errors.Select(e => e.ErrorMessage));
        }
        finally
        {
            if (!_desechado) _enCurso = false;
        }
    }

    public void Dispose()
    {
        _desechado = true;
        _ciclo.Cancel();
        _ciclo.Dispose();
    }
}
