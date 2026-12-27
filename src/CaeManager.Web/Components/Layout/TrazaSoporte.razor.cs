using CaeManager.Domain.Soporte;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.JSInterop;

namespace CaeManager.Web.Components.Layout;

/// <summary>
/// Captura la navegación y las interacciones de una sesión de soporte.
///
/// La navegación se toma de <c>LocationChanged</c>, que en Blazor Server ve
/// también los cambios de página que no generan petición HTTP — un middleware
/// se los perdería.
///
/// Las interacciones llegan desde <c>trazaSoporte.js</c>, que las acumula en
/// el navegador y las envía por lotes: un viaje al servidor por clic haría
/// del registro un problema de rendimiento mayor que el que resuelve.
///
/// Todo esto solo se engancha si la sesión es de soporte. Para el resto de
/// usuarios el componente no hace absolutamente nada.
/// </summary>
public partial class TrazaSoporte : IAsyncDisposable
{
    private bool _esSesionDeSoporte;

    /// <summary>
    /// El plano 3 (ADR-011 § 8), independiente de <see cref="_esSesionDeSoporte"/>
    /// —la vía heredada de <c>DelegacionTenant</c>— y leído directamente de
    /// <see cref="ClienteActivoSeleccionado"/> en vez de por
    /// <c>TrazaSoporteService</c>: ese servicio traza actividad contra una
    /// <c>DelegacionTenant</c> que una sesión privilegiada no tiene, y no hace
    /// falta duplicar esa lógica solo para mostrar un aviso — la auditoría del
    /// plano 3 ya la cubre <c>AuditoriaInterceptor</c> sobre los cambios de la
    /// propia entidad.
    /// </summary>
    private Guid? _sesionPrivilegiadaId;

    private DotNetObjectReference<TrazaSoporte>? _referencia;
    private IJSObjectReference? _modulo;
    private IJSObjectReference? _captura;
    private Task? _inicializacion;
    private bool _desmontado;
    private bool _capturaLista;
    private int _interaccionesRegistradas;

    protected override async Task OnInitializedAsync()
    {
        _esSesionDeSoporte = await Traza.EsSesionDeSoporteAsync();
        _sesionPrivilegiadaId = ClienteActivoSeleccionado.SesionPrivilegiadaIdSeleccionada;

        if (!_esSesionDeSoporte) return;

        NavigationManager.LocationChanged += AlCambiarDeUbicacion;

        // Se registra como navegación y no como "entró en la organización":
        // el componente se reinicializa en cada carga completa de página, así
        // que marcar aquí la entrada al workspace llenaba la traza de
        // entradas repetidas que no habían ocurrido. El hito real de entrada
        // ya lo marca AccesoConcedido al abrir la ventana; esto solo asegura
        // que la primera pantalla quede anotada, porque LocationChanged solo
        // dispara a partir del segundo cambio.
        await RegistrarAsync(TipoActividadSoporte.Navegacion, RutaRelativa(NavigationManager.Uri));
    }

    /// <summary>
    /// La condición NO es <c>firstRender</c>, y ese era el defecto — el mismo
    /// que <c>SelectorTema</c>: <see cref="OnInitializedAsync"/> consulta la
    /// base para saber si esto es una sesión de soporte, así que el primer
    /// render ocurre con <c>_esSesionDeSoporte</c> todavía en <c>false</c> y
    /// la guarda antigua salía por el segundo término; en el render siguiente,
    /// ya resuelto a <c>true</c>, salía por el primero. Las dos ramas se
    /// tapaban entre sí y el módulo <b>no se importaba nunca</b>.
    ///
    /// Su forma más dañina es que fallaba <b>solo</b> en el caso que importa:
    /// sin sesión de soporte, <c>ResolverSesionAsync</c> no toca la base y
    /// <c>OnInitializedAsync</c> completa de forma síncrona, así que la guarda
    /// antigua se comportaba bien justo cuando no había nada que hacer. Con
    /// sesión de soporte —la única vez que este módulo hace falta— la
    /// captura de interacciones del técnico no arrancaba, y el rastro
    /// quedaba con las navegaciones pero sin una sola <c>Interaccion</c>.
    /// Mudo por completo: nada fallaba, simplemente faltaba media auditoría.
    ///
    /// <para>Tampoco basta con mirar <c>_modulo</c>: queda a <c>null</c> mientras
    /// la importación está en vuelo, y un render en ese hueco (el propio
    /// <c>StateHasChanged</c> del aviso, por ejemplo) lanzaba una segunda
    /// importación y un segundo <c>iniciar</c> — dos listeners, y cada clic
    /// anotado dos veces en la traza. La tarea se asigna antes del primer
    /// <c>await</c>, así que el render siguiente ya la ve.</para>
    /// </summary>
    protected override Task OnAfterRenderAsync(bool firstRender)
    {
        if (!_esSesionDeSoporte || _inicializacion is not null || _desmontado) return Task.CompletedTask;

        _inicializacion = IniciarCapturaAsync();
        return _inicializacion;
    }

    private async Task IniciarCapturaAsync()
    {
        _referencia = DotNetObjectReference.Create(this);
        _modulo = await JSRuntime.InvokeAsync<IJSObjectReference>("import", "./js/trazaSoporte.js");
        if (_desmontado) return;

        // Se guarda aunque el componente se desmonte mientras tanto: DisposeAsync espera
        // a esta tarea y usa la captura para vaciar el lote y desenganchar.
        _captura = await _modulo.InvokeAsync<IJSObjectReference>("iniciar", _referencia);
        if (_desmontado) return;

        _capturaLista = true;
        await InvokeAsync(StateHasChanged);
    }

    /// <summary>
    /// Recibe un lote de interacciones desde el navegador. Público e
    /// invocable desde JS por necesidad del interop; no acepta nada que no
    /// sea texto descriptivo, así que no amplía la superficie de ataque.
    /// </summary>
    [JSInvokable]
    public async Task RegistrarInteraccionesAsync(string[] descripciones)
    {
        if (!_esSesionDeSoporte || descripciones.Length == 0) return;

        foreach (var descripcion in descripciones)
            await RegistrarAsync(TipoActividadSoporte.Interaccion, descripcion);

        // Solo confirmar el lote después de persistirlo: la recarga al cambiar de Tenant
        // destruye este circuito y no debe adelantarse a las interacciones pendientes.
        _interaccionesRegistradas += descripciones.Length;
        if (!_desmontado)
            await InvokeAsync(StateHasChanged);
    }

    private async void AlCambiarDeUbicacion(object? remitente, LocationChangedEventArgs argumentos)
    {
        // async void es lo que exige la firma del evento; el try/catch evita
        // que un fallo al registrar derribe el circuito del usuario. Anotar
        // es importante, pero no más que seguir trabajando.
        try
        {
            await RegistrarAsync(TipoActividadSoporte.Navegacion, RutaRelativa(argumentos.Location));
        }
        catch (Exception)
        {
            // Se ignora a propósito: ya se registra en el servicio si procede.
        }
    }

    private Task RegistrarAsync(TipoActividadSoporte tipo, string? detalle) =>
        Traza.RegistrarAsync(tipo, detalle);

    /// <summary>Solo la ruta: la consulta de un listado lleva lo que se ha buscado, que puede ser un nombre.</summary>
    private string RutaRelativa(string uriAbsoluta) =>
        "/" + NavigationManager.ToBaseRelativePath(uriAbsoluta).Split('?', '#')[0];

    public async ValueTask DisposeAsync()
    {
        _desmontado = true;
        if (_esSesionDeSoporte)
            NavigationManager.LocationChanged -= AlCambiarDeUbicacion;

        try
        {
            if (_inicializacion is not null)
            {
                try
                {
                    await _inicializacion;
                }
                catch (Exception e) when (EsFalloDeInterop(e))
                {
                    // Ya se notificó en OnAfterRenderAsync; aquí solo se libera lo que exista.
                }
            }

            // detener() envía el lote pendiente y no resuelve hasta que
            // RegistrarInteraccionesAsync ha guardado ese lote y los que ya iban
            // en vuelo: la referencia .NET no puede liberarse antes, o el último
            // tramo de clics se perdería. Con tope, porque un navegador que ya no
            // contesta no puede retener el desmontaje del circuito.
            if (_captura is not null)
            {
                try
                {
                    using var tope = new CancellationTokenSource(TopeDetener);
                    await _captura.InvokeVoidAsync("detener", tope.Token);
                }
                catch (Exception e) when (EsFalloDeInterop(e))
                {
                    // Circuito caído o navegador sin respuesta: el lote es tan
                    // irrecuperable como al cerrar la pestaña sin pagehide.
                }
            }

            await LiberarAsync(_captura);
            await LiberarAsync(_modulo);
        }
        finally
        {
            _referencia?.Dispose();
        }
    }

    private static readonly TimeSpan TopeDetener = TimeSpan.FromSeconds(10);

    private static bool EsFalloDeInterop(Exception e) =>
        e is JSException or JSDisconnectedException or OperationCanceledException;

    private static async ValueTask LiberarAsync(IJSObjectReference? referencia)
    {
        if (referencia is null) return;
        try
        {
            await referencia.DisposeAsync();
        }
        catch (Exception e) when (EsFalloDeInterop(e))
        {
            // El circuito ya se cerró: no hay nada que liberar en el navegador.
        }
    }
}
