using CaeManager.Application.Common;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Components.Layout;
using CaeManager.Web.Features.AtajosGlobales.Recursos;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Localization;
using Microsoft.JSInterop;

namespace CaeManager.Web.Features.AtajosGlobales;

public partial class AtajosGlobales : IAsyncDisposable
{
    [Inject] private IJSRuntime JsRuntime { get; set; } = default!;
    [Inject] private NavigationManager NavigationManager { get; set; } = default!;

    private IJSObjectReference? _modulo;
    private IJSObjectReference? _suscripcion;
    private DotNetObjectReference<AtajosGlobales>? _referenciaDotNet;
    private IJSObjectReference? _moduloKeyTips;
    private IJSObjectReference? _suscripcionKeyTips;
    private bool _ayudaVisible;

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!firstRender) return;

        _modulo = await JsRuntime.InvokeAsync<IJSObjectReference>("import", "./js/atajos-globales.js");
        _referenciaDotNet = DotNetObjectReference.Create(this);
        _suscripcion = await _modulo.InvokeAsync<IJSObjectReference>("registrarAtajosGlobales", _referenciaDotNet);

        // KeyTips (Alt sola): un único registro para toda la aplicación, como los atajos
        // globales. El módulo no llama a C#: ejecuta el control pulsándolo. Solo necesita los
        // textos de su barra y de su anuncio a lectores de pantalla, ya localizados.
        _moduloKeyTips = await JsRuntime.InvokeAsync<IJSObjectReference>("import", "./js/keytips.js");
        _suscripcionKeyTips = await _moduloKeyTips.InvokeAsync<IJSObjectReference>("registrarKeyTips", new
        {
            raiz = Textos["KeyTipsBarraRaiz"].Value,
            nivel = Textos["KeyTipsBarraNivel"].Value,
            subir = Textos["KeyTipsBarraSubir"].Value,
            salir = Textos["KeyTipsBarraSalir"].Value,
            teclaSubir = Textos["KeyTipsTeclaSubir"].Value,
            teclaSalir = Textos["KeyTipsTeclaSalir"].Value,
            encendido = Textos["KeyTipsAnuncioEncendido"].Value,
            apagado = Textos["KeyTipsAnuncioApagado"].Value
        });
    }

    /// <summary>
    /// Entrada sin teclado a KeyTips, desde la chuleta: la cierra y enciende el modo (el módulo
    /// espera a que el diálogo desaparezca, porque con un Modal abierto no se enciende).
    /// </summary>
    private async Task MostrarKeyTipsAsync()
    {
        _ayudaVisible = false;
        StateHasChanged();
        if (_moduloKeyTips is not null)
            await _moduloKeyTips.InvokeVoidAsync("encenderKeyTips");
    }

    [Inject] private IServiceProvider Servicios { get; set; } = default!;

    [CascadingParameter] private Task<AuthenticationState>? EstadoAutenticacion { get; set; }

    /// <summary>
    /// Qué destinos de «g + letra» admite el rol de quien teclea (mismo criterio que el menú lateral, ver
    /// <see cref="AdmisionDeDestinos"/>). Se evalúa en cada pulsación contra la sesión de ese momento, que
    /// puede haber cambiado de rol desde el primer render.
    /// </summary>
    private async Task<Func<string, bool>> AdmiteDestinoAsync()
    {
        try
        {
            var contexto = await AdmisionDeDestinos.ContextoAsync(EstadoAutenticacion, Servicios, consultarPlataforma: false);
            return AdmisionDeDestinos.Predicado(contexto);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return _ => false;
        }
    }

    private Func<string, bool> _admiteDestinoChuleta = _ => false;
    private bool _ofreceCrear;
    private int _consultaAyuda;

    protected override async Task OnParametersSetAsync()
    {
        if (_ayudaVisible) await ActualizarAyudaAsync();
    }

    private async Task ActualizarAyudaAsync()
    {
        var consulta = ++_consultaAyuda;
        _admiteDestinoChuleta = _ => false;
        _ofreceCrear = false;
        var admite = await AdmiteDestinoAsync();
        var crear = await PuedeCrearAquiAsync(admite);
        if (consulta != _consultaAyuda) return;
        _ofreceCrear = crear;
        _admiteDestinoChuleta = admite;
    }

    private IEnumerable<DefinicionAtajo> AccionesOfrecidas =>
        CatalogoAtajos.Acciones.Where(a => a.Tecla switch
        {
            "u" => _admiteDestinoChuleta(CatalogoAtajos.RutaSubida),
            "n" => _ofreceCrear,
            _ => true,
        });

    private IEnumerable<DefinicionAtajo> AtajosDeNavegacionOfrecidos =>
        CatalogoAtajos.Navegacion.Where(a =>
            !CatalogoAtajos.DestinosNavegacion.TryGetValue(a.Tecla.Split(' ')[^1], out var destino)
            || _admiteDestinoChuleta(destino));

    /// <summary>
    /// «g + letra»: si el rol no admite el destino no navega (un atajo que lleva a «acceso denegado» es peor
    /// que uno que no hace nada). La puerta de la página sigue siendo la que autoriza.
    /// </summary>
    [JSInvokable]
    public async Task IrA(string tecla)
    {
        if (!CatalogoAtajos.DestinosNavegacion.TryGetValue(tecla, out var destino))
            return;

        if (!(await AdmiteDestinoAsync())(destino))
            return;

        NavigationManager.NavigateTo(destino);
    }

    [JSInvokable]
    public async Task CrearAqui()
    {
        var origen = NavigationManager.Uri;
        if (await PuedeCrearAquiAsync() && origen == NavigationManager.Uri)
            NavigationManager.NavigateTo($"/{RutaActual}?accion=crear", forceLoad: true);
    }

    private string RutaActual => AdmisionDeDestinos.Normalizar(NavigationManager.ToBaseRelativePath(NavigationManager.Uri));

    private async Task<bool> PuedeCrearAquiAsync(Func<string, bool>? admite = null)
    {
        // «n» solo actúa sobre la base exacta de la lista, nunca sobre una ficha.
        var ruta = RutaActual;
        if (!CatalogoAtajos.BasesConCreacionRapida.Contains(ruta)) return false;
        if (!await SoloConEscritura.PuedeEscribirAsync(EstadoAutenticacion)) return false;
        admite ??= await AdmiteDestinoAsync();
        if (!admite(ruta)) return false;
        try
        {
            var empresa = await ContextoEmpresaActiva.ResolverAsync(Servicios.GetRequiredService<IMediator>(), Servicios.GetRequiredService<ITenantActual>());
            return !empresa.SinSeleccion;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

    [JSInvokable]
    public async Task IrASubir()
    {
        if ((await AdmiteDestinoAsync())(CatalogoAtajos.RutaSubida))
            NavigationManager.NavigateTo(CatalogoAtajos.RutaSubida);
    }

    [JSInvokable]
    public async Task AlternarAyuda()
    {
        _ayudaVisible = !_ayudaVisible;
        if (_ayudaVisible) await ActualizarAyudaAsync();
        StateHasChanged();
    }

    public async ValueTask DisposeAsync()
    {
        // H5 (Project-Hydra-Negocio/tecnico/docs/ux-audit/16-transversales.md): mismo motivo que
        // AtajosListaTeclado.razor — el circuito puede desconectarse antes
        // de que corra este Dispose.
        try
        {
            if (_suscripcion is not null)
            {
                await _suscripcion.InvokeVoidAsync("dispose");
                await _suscripcion.DisposeAsync();
            }

            if (_modulo is not null)
                await _modulo.DisposeAsync();

            if (_suscripcionKeyTips is not null)
            {
                await _suscripcionKeyTips.InvokeVoidAsync("dispose");
                await _suscripcionKeyTips.DisposeAsync();
            }

            if (_moduloKeyTips is not null)
                await _moduloKeyTips.DisposeAsync();
        }
        catch (JSDisconnectedException)
        {
        }

        _referenciaDotNet?.Dispose();
    }
}
