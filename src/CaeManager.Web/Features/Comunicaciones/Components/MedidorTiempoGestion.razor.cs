using CaeManager.Application.Telemetria.Commands.RegistrarTramoGestion;
using CaeManager.Application.Telemetria.Queries.ObtenerTiempoGestionConversacion;
using CaeManager.Domain.Common;
using CaeManager.Domain.Telemetria;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace CaeManager.Web.Features.Comunicaciones.Components;

/// <summary>
/// Mide cuánto tiempo lleva el Gestor trabajando esta conversación y lo muestra
/// en pantalla mientras lo hace.
///
/// Tres decisiones que no son cosméticas y no deben deshacerse sin volver a
/// pasar por la circular del art. 87 LOPDGDD:
/// <list type="number">
/// <item>El contador es <b>visible</b>. Nada se cuenta en segundo plano sin que
/// la persona medida lo vea, y lo que ve es exactamente lo que se guarda.</item>
/// <item>Hay <b>pausa manual</b>. Una llamada o una reunión no son tiempo de
/// gestión, y quien trabaja debe poder decirlo sin pedir permiso.</item>
/// <item>La señal de actividad es el <b>ciclo de vida de la página</b>, no los
/// periféricos (ver <c>wwwroot/js/medidor-tiempo.js</c>).</item>
/// </list>
///
/// Los segundos visibles los avanza el navegador (<c>MedidorTiempoGestion.razor.js</c>), no el
/// servidor: el componente solo renderiza al cambiar de estado o al guardar el tiempo, nunca por
/// segundo ni en pausa (R-12). Lo medido y lo guardado se siguen calculando aquí, sin cambios.
///
/// Todo el componente se desactiva con <c>ParametroSistema.MedicionTiempoActiva</c>:
/// apagado no se carga el módulo JS ni se escribe una sola fila.
/// </summary>
public partial class MedidorTiempoGestion : ComponentBase, IAsyncDisposable
{
    [Inject] private IMediator Mediator { get; set; } = default!;
    [Inject] private IJSRuntime JsRuntime { get; set; } = default!;
    /// <summary>Reloj de la aplicación (el mismo que el resto de lectores de hora; los tests lo gobiernan). En producción es TimeProvider.System, igual que el DateTime.UtcNow de antes.</summary>
    [Inject] private TimeProvider Time { get; set; } = default!;

    [Parameter, EditorRequired] public Guid ConversacionId { get; set; }

    /// <summary>
    /// El servidor ha rechazado una operación con un código que confirma, o puede confirmar, que ya no se alcanza la Conversación (ver
    /// <see cref="RechazoDeAcceso"/>). Se guarda antes de esperar: lleva la apertura con la que la página lo pintó. Opcional.
    /// </summary>
    [Parameter] public EventCallback<RechazoDeAcceso> OnAccesoRechazado { get; set; }

    private const string ModuloReloj = "./Features/Comunicaciones/Components/MedidorTiempoGestion.razor.js";

    private IJSObjectReference? _modulo;
    private IJSObjectReference? _moduloReloj;
    private bool _cargandoModulos;
    private bool _iniciarEntorno;
    private ElementReference _valor;
    private DotNetObjectReference<MedidorTiempoGestion>? _referencia;

    private bool _medicionActiva;
    private int _segundosInactividad = 120;

    /// <summary>Segundos ya guardados en tramos anteriores de esta persona sobre este hilo — el contador arranca desde aquí, no desde cero.</summary>
    private int _segundosPrevios;

    private Guid _conversacionMedida;
    private Guid _conversacionSolicitada;
    private int _apertura;
    private DateTime? _tramoInicioUtc;
    private DateTime? _ultimoReanudadoUtc;
    private int _segundosAcumuladosDelTramo;
    private bool _pausaManual;
    private bool _pausaEntorno;
    private string? _motivoPausaEntorno;

    private bool EnPausa => _pausaManual || _pausaEntorno;

    /// <summary>El tiempo avanza ahora mismo: ni pausado ni congelado a la espera de un tramo nuevo.</summary>
    private bool Corriendo => !EnPausa && _ultimoReanudadoUtc is not null;

    private string TextoEstado => _pausaManual
        ? "En pausa — tarea externa"
        : _pausaEntorno
            ? _motivoPausaEntorno switch
            {
                "inactividad" => "En pausa — sin actividad",
                _ => "En pausa — pestaña en segundo plano"
            }
            : "Midiendo";

    private string TextoTiempo
    {
        get
        {
            var total = TimeSpan.FromSeconds(_segundosPrevios + SegundosDelTramoAhora());
            return total.TotalHours >= 1
                ? $"{(int)total.TotalHours}h {total.Minutes:00}m"
                : $"{total.Minutes:00}:{total.Seconds:00}";
        }
    }

    protected override async Task OnParametersSetAsync()
    {
        if (ConversacionId == _conversacionSolicitada) return;
        var conversacion = _conversacionSolicitada = ConversacionId;
        var apertura = ++_apertura;
        _iniciarEntorno = false;

        // Cambiar de hilo cierra el tramo del anterior: lo que se estaba midiendo era
        // trabajo sobre aquella conversación, no sobre esta.
        var cierre = CerrarTramoAsync(MotivoCierreSesionGestion.NavegacionFuera);
        _medicionActiva = false;
        await cierre;
        if (_retirado || apertura != _apertura || conversacion == Guid.Empty) return;

        var estado = await Mediator.Send(new ObtenerTiempoGestionConversacionQuery(conversacion));
        if (_retirado || apertura != _apertura) return;

        _conversacionMedida = conversacion;
        _pausaManual = false;
        _pausaEntorno = false;
        _motivoPausaEntorno = null;
        _medicionActiva = estado.MedicionActiva;
        _segundosPrevios = estado.SegundosAcumulados;
        _segundosInactividad = estado.SegundosInactividadPausa;

        if (_medicionActiva)
        {
            _iniciarEntorno = true;
            await ArrancarTramoAsync();
        }
    }

    protected override async Task OnAfterRenderAsync(bool primeraVez)
    {
        if (!_medicionActiva || !RendererInfo.IsInteractive) return;

        // Un render que llegue mientras se cargan los módulos no los carga dos veces: el que los
        // carga sincroniza el reloj al terminar con el estado de ese momento.
        if (_cargandoModulos) return;

        if (_modulo is null || _moduloReloj is null || _iniciarEntorno)
        {
            _cargandoModulos = true;
            try
            {
                if (_modulo is null)
                {
                    _modulo = await ImportarAsync("./js/medidor-tiempo.js");
                    if (_modulo is null) return;
                    _referencia = DotNetObjectReference.Create(this);
                }

                // Escuchar el foco antes de esperar al reloj visible. Si cambia la Conversación
                // en cualquiera de las esperas, queda pendiente el arranque de la nueva apertura.
                do
                {
                    if (!_medicionActiva || _retirado) return;
                    if (_iniciarEntorno)
                    {
                        _iniciarEntorno = false;
                        await _modulo.InvokeVoidAsync("iniciar", ClaveJs, _referencia, _segundosInactividad, _apertura);
                    }

                    if (!_medicionActiva || _retirado) return;
                    _moduloReloj ??= await ImportarAsync(ModuloReloj);
                }
                while (_iniciarEntorno);
            }
            finally
            {
                _cargandoModulos = false;
            }
        }

        if (!_retirado && _medicionActiva) await SincronizarRelojAsync();
    }

    /// <summary>
    /// Si el medidor se retiró mientras se cargaba el módulo, <see cref="DisposeAsync"/> no lo vio: se suelta aquí y no se arranca nada
    /// que ya nadie pararía.
    /// </summary>
    private async Task<IJSObjectReference?> ImportarAsync(string ruta)
    {
        var modulo = await JsRuntime.InvokeAsync<IJSObjectReference>("import", ruta);
        if (!_retirado) return modulo;

        try
        {
            await modulo.DisposeAsync();
        }
        catch (JSDisconnectedException)
        {
            // El circuito ya se fue; no queda nada que soltar.
        }

        return null;
    }

    /// <summary>
    /// Le da al navegador lo que necesita para avanzar los segundos visibles por su cuenta: la base
    /// (lo mismo que <see cref="TextoTiempo"/> pinta ahora), si corre y el tope del tramo. El servidor
    /// solo renderiza al cambiar de estado o al guardar el tiempo; entre renders no manda nada.
    /// </summary>
    private async Task SincronizarRelojAsync()
    {
        if (_moduloReloj is null) return;

        var baseSegundos = _segundosPrevios + SegundosDelTramoAhora();
        var tope = _segundosPrevios + RegistrarTramoGestionCommandHandler.SegundosMaximosPorTramo;

        try
        {
            await _moduloReloj.InvokeVoidAsync("sincronizar", _valor, baseSegundos, Corriendo, tope);
        }
        catch (JSDisconnectedException)
        {
            // El circuito ya se fue; no queda reloj que pintar.
        }
    }

    /// <summary>
    /// De cada instancia y no de la Conversación: al volver a abrirla, el medidor nuevo puede arrancar antes de que el anterior termine
    /// de retirarse, y su «detener» pararía el que acaba de empezar.
    /// </summary>
    private string ClaveJs { get; } = $"medidor-{Guid.NewGuid():N}";

    private Task ArrancarTramoAsync()
    {
        var ahora = Time.GetUtcNow().UtcDateTime;
        _tramoInicioUtc = ahora;
        _ultimoReanudadoUtc = ahora;
        _segundosAcumuladosDelTramo = 0;
        return Task.CompletedTask;
    }

    private int SegundosDelTramoAhora()
    {
        var enCurso = Corriendo && _ultimoReanudadoUtc is { } desde
            ? (int)(Time.GetUtcNow().UtcDateTime - desde).TotalSeconds
            : 0;

        return Math.Min(_segundosAcumuladosDelTramo + enCurso, RegistrarTramoGestionCommandHandler.SegundosMaximosPorTramo);
    }

    private void Congelar()
    {
        if (_ultimoReanudadoUtc is { } desde)
            _segundosAcumuladosDelTramo += (int)(Time.GetUtcNow().UtcDateTime - desde).TotalSeconds;

        _ultimoReanudadoUtc = null;
    }

    [JSInvokable]
    public async Task EnPausaPorEntorno(string? motivo, int apertura)
    {
        if (_retirado || !_medicionActiva || apertura != _apertura) return;
        if (_pausaEntorno)
        {
            _motivoPausaEntorno = motivo;
            await InvokeAsync(StateHasChanged);
            return;
        }

        if (!_pausaManual) Congelar();
        _pausaEntorno = true;
        _motivoPausaEntorno = motivo;

        // La inactividad cierra el tramo, no solo lo pausa: si nadie vuelve, lo
        // trabajado hasta aquí ya está guardado en vez de perderse con el circuito.
        if (motivo == "inactividad")
            await CerrarTramoAsync(MotivoCierreSesionGestion.Inactividad, reiniciar: true);

        await InvokeAsync(StateHasChanged);
    }

    [JSInvokable]
    public async Task ReanudadoPorEntorno(string? _, int apertura)
    {
        if (_retirado || !_medicionActiva || apertura != _apertura || !_pausaEntorno) return;

        _pausaEntorno = false;
        _motivoPausaEntorno = null;
        if (!_pausaManual) _ultimoReanudadoUtc = Time.GetUtcNow().UtcDateTime;

        await InvokeAsync(StateHasChanged);
    }

    private async Task AlternarPausaManualAsync()
    {
        if (_pausaManual || _motivoPausaEntorno == "inactividad")
        {
            _pausaManual = false;
            if (!_pausaEntorno) _ultimoReanudadoUtc = Time.GetUtcNow().UtcDateTime;
            await MarcarInteraccionAsync();
            return;
        }

        Congelar();
        _pausaManual = true;
        await CerrarTramoAsync(MotivoCierreSesionGestion.PausaManual, reiniciar: true);
    }

    /// <summary>
    /// Lo llama la Bandeja cuando el Gestor CAE completa una acción real sobre el hilo
    /// (responder, confirmar una sugerencia, cambiar el estado): cierra el tramo con
    /// motivo <see cref="MotivoCierreSesionGestion.AccionCompletada"/> y abre uno nuevo.
    /// </summary>
    public async Task RegistrarAccionCompletadaAsync()
    {
        if (!_medicionActiva) return;

        Congelar();
        await CerrarTramoAsync(MotivoCierreSesionGestion.AccionCompletada, reiniciar: true);

        // Si el rechazo del tramo cerró la conversación, el módulo ya está soltado.
        if (_retirado) return;
        await MarcarInteraccionAsync();
        await InvokeAsync(StateHasChanged);
    }

    private async Task MarcarInteraccionAsync()
    {
        if (_modulo is not null)
        {
            try { await _modulo.InvokeVoidAsync("marcarInteraccion", ClaveJs); }
            catch (JSDisconnectedException) { }
        }
    }

    private async Task CerrarTramoAsync(MotivoCierreSesionGestion motivo, bool reiniciar = false)
    {
        if (!_medicionActiva || _conversacionMedida == Guid.Empty || _tramoInicioUtc is not { } inicio) return;

        // Lo que sigue es de la conversación medida y de la apertura en que se midió, aunque al volver el componente enseñe otra.
        var conversacionId = _conversacionMedida;
        var alRechazar = OnAccesoRechazado;

        Congelar();
        var segundos = Math.Min(_segundosAcumuladosDelTramo, RegistrarTramoGestionCommandHandler.SegundosMaximosPorTramo);
        var fin = Time.GetUtcNow().UtcDateTime;

        _segundosPrevios += segundos;
        _segundosAcumuladosDelTramo = 0;
        _tramoInicioUtc = reiniciar ? fin : null;
        _ultimoReanudadoUtc = reiniciar && !EnPausa ? fin : null;

        if (segundos == 0) return;

        Error? rechazo = null;
        try
        {
            var resultado = await Mediator.Send(new RegistrarTramoGestionCommand(conversacionId, inicio, fin, segundos, motivo));
            if (resultado.EsFallido) rechazo = resultado.Error;
        }
        catch (Exception)
        {
            // Mejor esfuerzo: perder un tramo de telemetría nunca debe romper la
            // pantalla ni bloquear la gestión que el usuario está haciendo.
        }

        // Al pasar a medir otra conversación no avisa: la anterior ya no es la abierta. Al retirarse sí, porque la página también retira el
        // medidor para pintar una recarga de la misma conversación. Si lo retira por otra apertura o porque se va, el aviso lo descarta ella.
        if (rechazo is not null && motivo is not MotivoCierreSesionGestion.NavegacionFuera)
            await PerdidaDeAcceso.AvisarAsync(alRechazar, conversacionId, rechazo);
    }

    private bool _retirado;

    public async ValueTask DisposeAsync()
    {
        _retirado = true;
        await CerrarTramoAsync(MotivoCierreSesionGestion.CierreCircuito);

        if (_moduloReloj is not null)
        {
            try
            {
                await _moduloReloj.InvokeVoidAsync("detener", _valor);
                await _moduloReloj.DisposeAsync();
            }
            catch (JSDisconnectedException)
            {
                // El circuito ya se fue; el navegador descarta el intervalo con la página.
            }
        }

        if (_modulo is not null)
        {
            try
            {
                await _modulo.InvokeVoidAsync("detener", ClaveJs);
                await _modulo.DisposeAsync();
            }
            catch (JSDisconnectedException)
            {
                // El circuito ya se fue; no hay nada que limpiar en el navegador.
            }
        }

        _referencia?.Dispose();
        GC.SuppressFinalize(this);
    }
}
