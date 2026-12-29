using System.Security.Claims;
using CaeManager.Application.Common;
using CaeManager.Web.Features.AsistenteIa.Recursos;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.Extensions.Localization;
using Microsoft.JSInterop;

namespace CaeManager.Web.Features.AsistenteIa;

public partial class BotonAsistenteIa : IDisposable
{
    [Inject] private AsistenteIaService AsistenteIaService { get; set; } = default!;
    [Inject] private DisponibilidadAsistente Disponibilidad { get; set; } = default!;
    [Inject] private IStringLocalizer<TextosAsistenteIa> Textos { get; set; } = default!;
    [Inject] private NavigationManager NavigationManager { get; set; } = default!;
    [Inject] private IJSRuntime JsRuntime { get; set; } = default!;
    [Inject] private AuthenticationStateProvider AuthenticationStateProvider { get; set; } = default!;
    [Inject] private ICurrentUserService UsuarioActual { get; set; } = default!;

    private bool _enPantallaCompleta;

    /// <summary>Falso mientras no se conoce el papel: el botón no se enseña para retirarlo después.</summary>
    private bool _papelAdmiteElAsistente;

    /// <summary>
    /// La pista de primera vez. Empieza oculta: solo se enseña cuando vega.js confirma que
    /// este usuario no la ha visto nunca, para que no parpadee en cada pantalla.
    /// </summary>
    private bool _mostrarPista;

    /// <summary>
    /// La pista ya ha salido a la vista y así se ha recordado. Se enseña una vez: con salir
    /// basta, no hay que pulsar «Entendido» para que no vuelva.
    /// </summary>
    private bool _pistaRecordada;

    private string _ruta = "";

    private bool BotonALaVista => Disponibilidad.Alguna && _papelAdmiteElAsistente && !_enPantallaCompleta;

    private string? _usuario;
    private IJSObjectReference? _modulo;

    protected override void OnInitialized()
    {
        _ruta = Ruta(NavigationManager.Uri);
        _enPantallaCompleta = Vega.EsPantallaCompleta(NavigationManager.ToBaseRelativePath(NavigationManager.Uri));
        NavigationManager.LocationChanged += AlCambiarDeRuta;
        AsistenteIaService.Cambio += AlCambiarVega;
    }

    protected override async Task OnInitializedAsync()
    {
        if (Disponibilidad.Alguna)
            _papelAdmiteElAsistente = await DisponibilidadAsistente.AdmiteAlPapelActivoAsync(UsuarioActual);
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (_mostrarPista && BotonALaVista && !_pistaRecordada)
        {
            _pistaRecordada = true;
            await MarcarPistaVistaAsync();
        }

        if (!firstRender || !Disponibilidad.Alguna) return;

        var estado = await AuthenticationStateProvider.GetAuthenticationStateAsync();
        _usuario = estado.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "anonimo";
        _modulo = await JsRuntime.InvokeAsync<IJSObjectReference>("import", "./js/vega.js");
        var vista = await _modulo.InvokeAsync<bool>("pistaVista", _usuario);
        if (!vista && !AsistenteIaService.Abierto)
        {
            _mostrarPista = true;
            StateHasChanged();
        }
    }

    private void Abrir() => AsistenteIaService.Abrir();

    private void Entendido()
    {
        _mostrarPista = false;
    }

    /// <summary>La pista se retira al pulsar Entendido, al abrir Vega o al ir a otra pantalla.</summary>
    private void AlCambiarVega()
    {
        if (!AsistenteIaService.Abierto || !_mostrarPista) return;
        _ = InvokeAsync(() =>
        {
            _mostrarPista = false;
            StateHasChanged();
        });
    }

    private async Task MarcarPistaVistaAsync()
    {
        if (_modulo is null || _usuario is null) return;
        try
        {
            await _modulo.InvokeVoidAsync("marcarPistaVista", _usuario);
        }
        catch (JSDisconnectedException)
        {
            // Circuito cerrado: la próxima vez la pista vuelve a salir, sin más daño.
        }
    }

    private void AlCambiarDeRuta(object? sender, LocationChangedEventArgs e)
    {
        var enPantalla = Vega.EsPantallaCompleta(NavigationManager.ToBaseRelativePath(e.Location));
        // Filtrar o abrir una ficha cambia la consulta, no la pantalla: la pista sigue.
        var ruta = Ruta(e.Location);
        var retirarPista = _mostrarPista && _pistaRecordada && ruta != _ruta;
        _ruta = ruta;
        if (enPantalla == _enPantallaCompleta && !retirarPista) return;
        _ = InvokeAsync(() =>
        {
            _enPantallaCompleta = enPantalla;
            if (retirarPista) _mostrarPista = false;
            StateHasChanged();
        });
    }

    private static string Ruta(string url) => new Uri(url).AbsolutePath;

    public void Dispose()
    {
        NavigationManager.LocationChanged -= AlCambiarDeRuta;
        AsistenteIaService.Cambio -= AlCambiarVega;
        _ = DesecharModuloAsync();
    }

    private async Task DesecharModuloAsync()
    {
        if (_modulo is null) return;
        try
        {
            await _modulo.DisposeAsync();
        }
        catch (JSDisconnectedException)
        {
        }
    }
}
