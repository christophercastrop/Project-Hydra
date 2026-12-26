using CaeManager.Application.Common;
using CaeManager.Application.Comercial.Commands.ActualizarEstadoComercialTenant;
using CaeManager.Application.Comercial.Commands.RegistrarSuscripcionTenant;
using CaeManager.Application.Comercial.Queries.ObtenerEstadoComercialTenants;
using CaeManager.Application.Tenants.Commands.ReactivarTenant;
using CaeManager.Application.Tenants.Commands.SuspenderTenant;
using CaeManager.Domain.Common;
using CaeManager.Domain.Tenants;
using CaeManager.Web.Components.DesignSystem;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace CaeManager.Web.Features.Comercial.Pages;

/// <summary>
/// Panel interno de plataforma (Horizonte 1.7, "Billing mínimo viable") —
/// no es autoservicio: la suscripción se crea en Stripe fuera de TALVEG y
/// aquí solo se registra su Id. Mismo criterio de alcance que ClavesApi.razor
/// (P3-29): panel interno, nunca gestionado por el propio tenant.
///
/// <para>
/// <b>Plano comercial, y solo ese.</b> Cada fila es un <c>Tenant</c>: el
/// Tenant beneficiario de la suscripción, el tenant cuyas escrituras bloquea
/// <c>GateComercialTenantBehavior</c> en «Solo lectura» y «Suspendida». Quién
/// paga (el Pagador TALVEG) es el Customer de Stripe: TALVEG solo guarda su
/// identificador (<c>StripeCustomerId</c>), no lo pinta y nunca lo deduce del
/// tenant. El agregado <c>Tenant</c> no lleva plan, importe ni fecha de
/// renovación. La entidad <c>ProductoContratado</c> (alta autónoma, A5b) existe,
/// y solo la crea la contratación de la línea Inbound por el Actor de Plataforma
/// (<c>ContratarLineaInboundCommand</c>, B-04a), pero esta pantalla no la lee:
/// no inventa ninguno de esos datos.
/// </para>
///
/// <para>
/// <b>Escrituras.</b> Vincular, cambiar la suscripción, resincronizar y, desde la decisión D-3, suspender
/// y reactivar, que es el plano de plataforma y no el comercial: la suspensión
/// operativa por incidente o seguridad, y su columna va aparte de la del estado
/// comercial. Todas pasan por <see cref="DialogoConfirmacion"/> con su efecto
/// real y llevan guarda propia contra el doble clic, además de la del diálogo.
/// </para>
///
/// <para>
/// <b>Carreras.</b> La carga captura <see cref="_versionCarga"/> antes del
/// <c>await</c> y descarta la respuesta si entretanto se pidió otra. Al
/// retirar el componente se cancela la consulta en vuelo y ninguna respuesta
/// tardía toca el estado.
/// </para>
/// </summary>
public partial class EstadoComercial : CaeManager.Web.Components.PaginaIntegrableConfiguracionBase, IAsyncDisposable
{
    private const string PrefijoSuscripcionStripe = "sub_";
    private const string CodigoSuscripcionCambiada = "Comercial.SuscripcionCambiada";

    [Inject] private IMediator Mediator { get; set; } = default!;
    [Inject] private ToastService ToastService { get; set; } = default!;
    [Inject] private ILogger<EstadoComercial> Logger { get; set; } = default!;
    [Inject] private IJSRuntime JsRuntime { get; set; } = default!;

    private readonly CancellationTokenSource _ciclo = new();
    private bool _desechado;
    private IJSObjectReference? _moduloPortapapeles;

    private IReadOnlyList<EstadoComercialTenantDto> _tenants = [];
    private bool _cargando;
    private bool _errorCarga;

    /// <summary>
    /// La lista ya se pintó al menos una vez. Mientras sea cierto, una recarga
    /// (tras vincular o actualizar) deja la tabla a la vista en vez de volver
    /// al esqueleto.
    /// </summary>
    private bool _listaPintada;

    private int _versionCarga;

    private Guid? _idEnfocado;

    private EstadoComercialTenantDto? _tenantAVincular;
    private bool _confirmandoVincular;
    private string _stripeSubscriptionId = string.Empty;
    private bool _vinculando;
    private string? _errorVincular;

    private EstadoComercialTenantDto? _tenantAActualizar;
    private Guid? _actualizandoTenantId;

    private EstadoComercialTenantDto? _tenantACambiarAcceso;
    private bool _cambiandoAcceso;

    private bool TenantASuspender => _tenantACambiarAcceso?.Estado is EstadoTenant.Activo;

    private string MensajeConfirmacionAcceso => _tenantACambiarAcceso is not { } tenant
        ? string.Empty
        : tenant.Estado is EstadoTenant.Activo
            ? Textos["EstadoComercialConfirmarSuspender", tenant.Nombre]
            : Textos["EstadoComercialConfirmarReactivar", tenant.Nombre];

    private bool FormularioVincularVisible => _tenantAVincular is not null && !_confirmandoVincular;

    private bool CambiaSuscripcion => _tenantAVincular?.StripeSubscriptionId is not null;

    private bool ConfirmacionVincularVisible => _tenantAVincular is not null && _confirmandoVincular;

    private string MensajeConfirmacionVincular
    {
        get
        {
            if (_tenantAVincular is not { } tenant) return string.Empty;

            var nueva = _stripeSubscriptionId.Trim();
            if (tenant.StripeSubscriptionId is { } actual)
                return Comercial["ConfirmarCambio", tenant.Nombre, actual, nueva];

            return $"Se vinculará {nueva} a la organización {tenant.Nombre}. TALVEG consultará esa " +
                   "suscripción en Stripe, guardará quién la paga según Stripe y aplicará el estado comercial que Stripe " +
                   $"devuelva: si es «Solo lectura» o «Suspendida», {tenant.Nombre} dejará de poder escribir. " +
                   "Esta pantalla no ofrece desvincularla después.";
        }
    }

    private string MensajeConfirmacionActualizar => _tenantAActualizar is null
        ? string.Empty
        : $"TALVEG consultará ahora en Stripe la suscripción {_tenantAActualizar.StripeSubscriptionId} y aplicará a " +
          $"{_tenantAActualizar.Nombre} el estado que devuelva. Si Stripe la da por impagada o cancelada, " +
          $"{_tenantAActualizar.Nombre} pasará a «Solo lectura» o «Suspendida» y dejará de poder escribir.";

    /// <summary>
    /// El texto que la pantalla enseña cuando vincular o actualizar fallan.
    /// Para los códigos que devuelven los propios handlers
    /// (<c>RegistrarSuscripcionTenantCommand</c> y
    /// <c>ActualizarEstadoComercialTenantCommand</c>) el mensaje es de la
    /// pantalla, en el vocabulario del plano comercial, y no depende del que
    /// traiga el handler: el de <c>Comercial.NoAutorizado</c> dice «ese
    /// cliente», y aquí cada fila es una organización. Un código que no está en la
    /// lista —los del proveedor de pago, los de validación, los del gate— se
    /// enseña con el mensaje que trae, porque la pantalla no sabe decirlo mejor.
    /// </summary>
    private string MensajeDeError(Error error) => error.Codigo switch
    {
        "Comercial.SinUsuario" => "No pudimos identificarte. Vuelve a iniciar sesión.",
        "Comercial.NoAutorizado" => "No tienes autorización de plataforma sobre esa organización.",
        "Comercial.TenantNoEncontrado" => "No encontramos esa organización.",
        "Comercial.TenantPlataforma" => "La organización de plataforma no es beneficiaria de ninguna suscripción.",
        "Comercial.SinSuscripcionVinculada" => "Esta organización todavía no tiene ninguna suscripción de Stripe vinculada.",
        "Comercial.SuscripcionYaVinculada" => Comercial["SuscripcionYaVinculada"],
        CodigoSuscripcionCambiada => Comercial["SuscripcionCambiadaPorOtro"],
        "Comercial.EstadoNoReconocido" =>
            "Stripe devolvió un estado de suscripción que no reconocemos. Revisa la suscripción directamente en Stripe.",
        _ => error.Mensaje,
    };

    protected override Task OnInitializedAsync() => CargarAsync();

    public async ValueTask DisposeAsync()
    {
        _desechado = true;
        _ciclo.Cancel();
        _ciclo.Dispose();

        if (_moduloPortapapeles is not null)
        {
            try
            {
                await _moduloPortapapeles.DisposeAsync();
            }
            catch (JSDisconnectedException)
            {
            }
        }
    }

    // ---------------------------------------------------------------- lista

    private Task ReintentarAsync() => CargarAsync();

    private async Task CargarAsync()
    {
        if (_desechado) return;

        var version = ++_versionCarga;
        _cargando = true;
        _errorCarga = false;

        IReadOnlyList<EstadoComercialTenantDto> tenants;
        try
        {
            tenants = await Mediator.Send(new ObtenerEstadoComercialTenantsQuery(), _ciclo.Token);
        }
        catch (Exception ex)
        {
            if (_desechado || version != _versionCarga) return;

            Logger.LogError("Error al cargar el estado comercial de los tenants. {Diagnostico}", DiagnosticoExcepcion.Describir(ex));
            _errorCarga = true;
            _listaPintada = false;
            _cargando = false;
            return;
        }

        if (_desechado || version != _versionCarga) return;

        _tenants = tenants;
        if (_idEnfocado is { } enfocado && tenants.All(t => t.TenantId != enfocado))
            _idEnfocado = null;

        _listaPintada = true;
        _cargando = false;
    }

    private Task ManejarAtajoAsync(string tecla)
    {
        if (_tenants.Count == 0) return Task.CompletedTask;

        var indiceActual = _idEnfocado is { } id ? IndiceDe(id) : -1;
        switch (tecla)
        {
            case "j":
                _idEnfocado = _tenants[Math.Min(indiceActual + 1, _tenants.Count - 1)].TenantId;
                break;
            case "k":
                _idEnfocado = _tenants[Math.Max(indiceActual - 1, 0)].TenantId;
                break;
            // "x" y "Enter" no hacen nada y es deliberado (P11, 2026-09-19): la
            // pantalla no tiene selección múltiple ni ficha que abrir, y la única
            // acción de fila es escribir (vincular una suscripción, cambiar el
            // estado comercial), que un atajo de "abrir" no debe disparar.
            default:
                return Task.CompletedTask;
        }

        StateHasChanged();
        return Task.CompletedTask;
    }

    private int IndiceDe(Guid tenantId)
    {
        for (var i = 0; i < _tenants.Count; i++)
        {
            if (_tenants[i].TenantId == tenantId) return i;
        }

        return -1;
    }

    private static string TextoActualizado(EstadoComercialTenantDto tenant) =>
        tenant.EstadoComercialActualizadoEnUtc?.EnHoraPeninsular().ToString("dd/MM/yyyy HH:mm") ?? "—";

    private async Task CopiarIdAsync(string idSuscripcion)
    {
        try
        {
            _moduloPortapapeles ??= await JsRuntime.InvokeAsync<IJSObjectReference>("import", "./js/clipboard.js");
            await _moduloPortapapeles.InvokeVoidAsync("copiarAlPortapapeles", idSuscripcion);
            ToastService.Mostrar("Se copió el id de suscripción al portapapeles.", TonoToast.Exito);
        }
        catch (Exception)
        {
            ToastService.Mostrar("No pudimos copiar al portapapeles.", TonoToast.Error);
        }
    }

    // ---------------------------------------------------------------- vincular

    private void AbrirVincular(EstadoComercialTenantDto tenant)
    {
        if (_vinculando) return;

        _tenantAVincular = tenant;
        _confirmandoVincular = false;
        _stripeSubscriptionId = string.Empty;
        _errorVincular = null;
    }

    /// <summary>
    /// P1-E2b: el formulario abre siempre vacío, así que hay algo que perder en cuanto
    /// se ha pegado un Id de suscripción de Stripe, también mientras se confirma. Lo leen
    /// ModalFormulario (con el formulario abierto) y el AvisoCambiosSinGuardar de la página (durante la confirmación); cerrado (también tras vincular) nunca.
    /// </summary>
    private bool HayCambiosSinGuardar =>
        _tenantAVincular is not null && !string.IsNullOrWhiteSpace(_stripeSubscriptionId);

    private void CerrarVincularDescartando()
    {
        _tenantAVincular = null;
        _confirmandoVincular = false;
        _stripeSubscriptionId = string.Empty;
        _errorVincular = null;
    }

    private void CambiarIdSuscripcion(string valor)
    {
        if (!FormularioVincularVisible || _vinculando) return;

        _stripeSubscriptionId = valor;
        _errorVincular = null;
    }

    private void CerrarFormularioVincular(bool visible)
    {
        if (visible || _vinculando) return;

        _tenantAVincular = null;
        _confirmandoVincular = false;
        _errorVincular = null;
    }

    /// <summary>
    /// Comprobación de forma, solo de pantalla: el validador del comando ya
    /// anuncia que el Id «empieza por sub_», y Stripe no lo reconocería de
    /// otra manera. Evita abrir la confirmación para algo que no puede ser una
    /// suscripción. La verdad sobre si existe la sigue diciendo Stripe.
    /// </summary>
    private void PedirConfirmacionVincular()
    {
        if (_tenantAVincular is null || _vinculando) return;

        if (!_stripeSubscriptionId.Trim().StartsWith(PrefijoSuscripcionStripe, StringComparison.Ordinal))
        {
            _errorVincular = CambiaSuscripcion
                ? Comercial["IdNuevaSuscripcionInvalido"].Value
                : "El identificador debe empezar por sub_. Cópialo del panel de Stripe.";
            return;
        }

        if (_stripeSubscriptionId.Trim() == _tenantAVincular.StripeSubscriptionId)
        {
            _errorVincular = Comercial["MismaSuscripcion"];
            return;
        }

        _errorVincular = null;
        _confirmandoVincular = true;
    }

    /// <summary>Cancelar la confirmación devuelve al formulario con lo que se había escrito.</summary>
    private void CerrarConfirmacionVincular(bool visible)
    {
        if (visible || _vinculando) return;

        _confirmandoVincular = false;
    }

    private async Task VincularAsync()
    {
        if (_tenantAVincular is not { } tenant || !_confirmandoVincular || _vinculando) return;

        _vinculando = true;
        _errorVincular = null;

        try
        {
            var resultado = await Mediator.Send(
                new RegistrarSuscripcionTenantCommand(tenant.TenantId, _stripeSubscriptionId.Trim(), tenant.StripeSubscriptionId));

            if (_desechado) return;

            if (resultado.EsFallido)
            {
                _errorVincular = MensajeDeError(resultado.Error);
                _confirmandoVincular = false;
                if (resultado.Error.Codigo == CodigoSuscripcionCambiada)
                    await CargarAsync();
                return;
            }

            _tenantAVincular = null;
            _confirmandoVincular = false;
            ToastService.Mostrar(tenant.StripeSubscriptionId is null
                ? "Suscripción vinculada."
                : Comercial["SuscripcionCambiada"].Value, TonoToast.Exito);
        }
        catch (Exception ex)
        {
            if (_desechado) return;

            Logger.LogError("Error al vincular la suscripción de Stripe del tenant {TenantId}. {Diagnostico}", tenant.TenantId, DiagnosticoExcepcion.Describir(ex));
            _errorVincular = CambiaSuscripcion
                ? Comercial["ErrorCambio"].Value
                : "No pudimos completar la vinculación. Vuelve a cargar la lista para ver en qué estado quedó.";
            _confirmandoVincular = false;
            return;
        }
        finally
        {
            _vinculando = false;
        }

        await CargarAsync();
    }

    // ---------------------------------------------------------------- actualizar

    private void PedirConfirmacionActualizar(EstadoComercialTenantDto tenant)
    {
        if (_actualizandoTenantId is not null) return;

        _tenantAActualizar = tenant;
    }

    private void CerrarConfirmacionActualizar(bool visible)
    {
        if (visible || _actualizandoTenantId is not null) return;

        _tenantAActualizar = null;
    }

    private async Task ActualizarDesdeStripeAsync()
    {
        if (_tenantAActualizar is not { } tenant || _actualizandoTenantId is not null) return;

        _actualizandoTenantId = tenant.TenantId;

        try
        {
            var resultado = await Mediator.Send(new ActualizarEstadoComercialTenantCommand(tenant.TenantId));

            if (_desechado) return;

            if (resultado.EsFallido)
            {
                ToastService.Mostrar(MensajeDeError(resultado.Error), TonoToast.Error);
                return;
            }

            ToastService.Mostrar("Estado comercial actualizado.", TonoToast.Exito);
        }
        catch (Exception ex)
        {
            if (_desechado) return;

            Logger.LogError("Error al actualizar desde Stripe el estado comercial del tenant {TenantId}. {Diagnostico}", tenant.TenantId, DiagnosticoExcepcion.Describir(ex));
            ToastService.Mostrar("No pudimos actualizar el estado comercial. Vuelve a cargar la lista para ver en qué estado quedó.", TonoToast.Error);
            return;
        }
        finally
        {
            _actualizandoTenantId = null;
            _tenantAActualizar = null;
        }

        await CargarAsync();
    }

    // ---------------------------------------------------------------- suspender y reactivar

    private void PedirConfirmacionAcceso(EstadoComercialTenantDto tenant)
    {
        if (_cambiandoAcceso) return;

        _tenantACambiarAcceso = tenant;
    }

    private void CerrarConfirmacionAcceso(bool visible)
    {
        if (visible || _cambiandoAcceso) return;

        _tenantACambiarAcceso = null;
    }

    private async Task CambiarAccesoAsync()
    {
        if (_tenantACambiarAcceso is not { } tenant || _cambiandoAcceso) return;

        _cambiandoAcceso = true;

        try
        {
            var suspender = tenant.Estado is EstadoTenant.Activo;
            var resultado = suspender
                ? await Mediator.Send(new SuspenderTenantCommand(tenant.TenantId))
                : await Mediator.Send(new ReactivarTenantCommand(tenant.TenantId));

            if (_desechado) return;

            if (resultado.EsFallido)
            {
                ToastService.Mostrar(MensajeDeError(resultado.Error), TonoToast.Error);
                return;
            }

            ToastService.Mostrar(Textos[suspender ? "EstadoComercialTenantSuspendido" : "EstadoComercialTenantReactivado"], TonoToast.Exito);
        }
        catch (Exception ex)
        {
            if (_desechado) return;

            Logger.LogError("Error al cambiar la suspensión del tenant {TenantId}. {Diagnostico}", tenant.TenantId, DiagnosticoExcepcion.Describir(ex));
            ToastService.Mostrar(Textos["EstadoComercialErrorCambiarAcceso"], TonoToast.Error);
            return;
        }
        finally
        {
            _cambiandoAcceso = false;
            _tenantACambiarAcceso = null;
        }

        await CargarAsync();
    }
}
