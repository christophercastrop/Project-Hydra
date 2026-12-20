using CaeManager.Application.Common;
using CaeManager.Web.Components.DesignSystem;
using Microsoft.AspNetCore.Components;

namespace CaeManager.Web.Components;

/// <summary>
/// Contención de errores de una raíz de circuito InteractiveServer (P1-E1b, P1-E1c). No se
/// hereda directamente: una página hereda de <see cref="PaginaInteractiva"/> y un islote
/// interactivo del layout de <see cref="IsloteInteractivo"/>; las dos bases solo cambian cómo
/// se presenta el aviso (lo exigen <c>PaginasInteractivasConLimiteDeErroresTests</c> e
/// <c>IslotesInteractivosConLimiteDeErroresTests</c>).
///
/// <para>
/// Por qué hace falta. Un componente con <c>@rendermode InteractiveServer</c> (en su
/// directiva o en el punto de uso, como los de MainLayout) es una raíz de su circuito, y
/// todas las raíces de una pantalla comparten circuito: una excepción no contenida en
/// cualquiera de ellas lo tumba y se lleva la pantalla entera. Un ErrorBoundary colocado
/// dentro de la raíz atrapa lo que falle al pintar su contenido y en sus componentes
/// hijos, pero nunca lo que lanza la propia raíz: su <c>OnInitializedAsync</c>/
/// <c>OnParametersSetAsync</c> corren antes de que el límite exista, y el receptor de sus
/// manejadores (<c>@onclick="Guardar"</c>, un <c>OnClick</c> de un hijo que apunta a un
/// método suyo) es la raíz, que está por encima del límite.
/// </para>
///
/// <para>
/// Qué hace: contiene las excepciones del ciclo de vida
/// (<see cref="SetParametersAsync"/>), de los manejadores de evento
/// (<see cref="IHandleEvent"/>) y de <c>OnAfterRender(Async)</c>
/// (<see cref="IHandleAfterRender"/>); las registra en el log y en Sentry por la misma
/// vía que <see cref="LimiteDeErrores"/> y marca <see cref="FalloDeRaiz"/>, con lo que
/// el límite sustituye el contenido por el aviso. El reintento recarga la pantalla: el
/// estado de una raíz cuya inicialización falló no es de fiar, así que no se vuelve a
/// pintar tal cual. El aviso nunca enseña el mensaje ni el tipo de la excepción.
/// </para>
///
/// <para>
/// Qué deja pasar: <see cref="NavigationException"/>, que es como NavigationManager
/// redirige durante el prerenderizado — contenerla rompería las redirecciones. Y, como
/// ComponentBase, una tarea cancelada no es un fallo.
/// </para>
/// </summary>
public abstract class RaizInteractiva : ComponentBase, IHandleEvent, IHandleAfterRender
{
    // Por IServiceProvider y no por [Inject] directo: el log y Sentry solo se necesitan
    // cuando algo falla, y pedirlos al construir haría de ellos una precondición para
    // pintar cualquier raíz sana (y para cada test de página o de islote). Si faltaran en
    // producción, GetRequiredService falla en voz alta al primer error.
    [Inject] private IServiceProvider Servicios { get; set; } = default!;

    private bool _yaNotificadoTrasPintar;

    // Solo PaginaInteractiva e IsloteInteractivo: el aviso depende de cuál de las dos es.
    private protected RaizInteractiva()
    {
    }

    /// <summary>
    /// La raíz lanzó en su ciclo de vida o en un manejador y se ha contenido: su
    /// <see cref="LimiteDeErrores"/> muestra el aviso en lugar del contenido.
    /// </summary>
    public bool FalloDeRaiz { get; private set; }

    public override async Task SetParametersAsync(ParameterView parameters)
    {
        try
        {
            await base.SetParametersAsync(parameters);
        }
        catch (Exception excepcion) when (DebeContenerse(excepcion))
        {
            Contener(excepcion);
        }
    }

    // Mismo contrato que la implementación explícita de ComponentBase (repintar al
    // empezar y al terminar; una tarea cancelada no es un fallo), con el fallo contenido.
    async Task IHandleEvent.HandleEventAsync(EventCallbackWorkItem callback, object? arg)
    {
        try
        {
            var tarea = callback.InvokeAsync(arg);
            var hayQueEsperar = tarea.Status is not (TaskStatus.RanToCompletion or TaskStatus.Canceled);
            StateHasChanged();
            if (!hayQueEsperar)
            {
                return;
            }

            try
            {
                await tarea;
            }
            catch when (tarea.IsCanceled)
            {
                return;
            }

            StateHasChanged();
        }
        catch (Exception excepcion) when (DebeContenerse(excepcion))
        {
            Contener(excepcion);
        }
    }

    // Replica la implementación explícita de ComponentBase (que no se puede invocar desde
    // aquí): primera vez = firstRender. Con la raíz ya caída no se vuelve a llamar a sus
    // ganchos: uno que fallara siempre repintaría y volvería a fallar sin fin.
    async Task IHandleAfterRender.OnAfterRenderAsync()
    {
        if (FalloDeRaiz)
        {
            return;
        }

        var primeraVez = !_yaNotificadoTrasPintar;
        _yaNotificadoTrasPintar = true;
        try
        {
            OnAfterRender(primeraVez);
            var tarea = OnAfterRenderAsync(primeraVez);
            try
            {
                await tarea;
            }
            catch when (tarea.IsCanceled)
            {
                // Como el renderizador: una tarea cancelada (el token de la raíz al
                // desecharla, un interop que se abandona) no es un fallo. Revisión Codex.
                return;
            }
        }
        catch (Exception excepcion) when (DebeContenerse(excepcion))
        {
            Contener(excepcion);
        }
    }

    /// <summary>
    /// Vuelve a pedir los datos y repinta cada vez que cambia el estado materializado de un Tenant que este circuito ha
    /// leído (<see cref="RepintadoPorCambioDeEstado"/>, diseño § 13.11). Quien lo pide lo libera en su <c>Dispose</c>. Sin
    /// caché en el ámbito no escucha nada (<c>null</c>). Antes de cada relectura vuelve a comprobar el acceso
    /// (<see cref="RevalidarAccesoAntesDeReleerAsync"/>). Si falla la comprobación o la relectura, la página conserva lo que
    /// enseñaba y lo dice (<see cref="CambiosSinCargar"/>).
    /// </summary>
    /// <param name="recargar">Relee y pinta (<c>StateHasChanged</c>), y lanza si no pudo leer; corre en el despachador del componente.</param>
    protected RepintadoPorCambioDeEstado? EscucharCambiosDeEstado(Func<Task> recargar) =>
        _cambiosDeEstado = RepintadoPorCambioDeEstado.Escuchar(
            Servicios.GetService(typeof(CaeManager.Application.EstadoMaterializado.Frescura.CacheEstadoCircuito))
                as CaeManager.Application.EstadoMaterializado.Frescura.CacheEstadoCircuito,
            InvokeAsync,
            cancelacion => ReleerPorCambioDeEstadoAsync(recargar, cancelacion),
            excepcion => LimiteDeErrores.Registrar(Servicios, excepcion),
            Servicios.GetService(typeof(ITenantActual)) as IAvisoSeleccionRetirada,
            AlRetirarseLaSeleccionDeLosCambios);

    private RepintadoPorCambioDeEstado? _cambiosDeEstado;
    private int _seleccionesRetiradas;

    /// <summary>
    /// Hay cambios avisados que no se pudieron cargar y la página sigue con lo anterior: <see cref="LimiteDeErrores"/> lo dice
    /// sobre el contenido, con «Actualizar». Se retira con la relectura siguiente que salga bien o al empezar una carga pedida por
    /// la persona (<see cref="RetirarAvisoDeCambiosSinCargar"/>), que enseña su propio resultado o su propio error.
    /// </summary>
    internal bool CambiosSinCargar { get; private set; }

    /// <summary>«Actualizar» del aviso: la misma relectura, con la misma comprobación del acceso.</summary>
    internal void ActualizarCambios() => _cambiosDeEstado?.PedirRelectura();

    /// <summary>La página va a cargar de nuevo lo que enseña. Un fallo posterior, también durante esa carga, vuelve a avisar.</summary>
    protected void RetirarAvisoDeCambiosSinCargar() => CambiosSinCargar = false;

    private async Task ReleerPorCambioDeEstadoAsync(Func<Task> recargar, CancellationToken cancelacion)
    {
        var retiradas = Volatile.Read(ref _seleccionesRetiradas);
        try
        {
            if (!await RevalidarAccesoAntesDeReleerAsync(cancelacion)) return;
            await recargar();
        }
        catch (OperationCanceledException) when (Servicios.GetService<PuertaAccesoDatos>() is { Cerrada: true })
        {
            // El circuito se cerró: ni es un fallo ni hay a quién decírselo.
            return;
        }
        catch (Exception) when (!cancelacion.IsCancellationRequested)
        {
            if (retiradas == Volatile.Read(ref _seleccionesRetiradas))
            {
                CambiosSinCargar = true;
                StateHasChanged();
            }

            throw;
        }

        if (!CambiosSinCargar) return;
        CambiosSinCargar = false;
        StateHasChanged();
    }

    // En el hilo de quien retira la selección. Lo que no se pudo cargar era de la organización anterior.
    private void AlRetirarseLaSeleccionDeLosCambios()
    {
        Interlocked.Increment(ref _seleccionesRetiradas);
        _ = InvokeAsync(() =>
        {
            CambiosSinCargar = false;
            StateHasChanged();
        });
    }

    /// <summary>
    /// Va antes de toda relectura que la persona no ha pedido (<see cref="AccesoDeRelecturaAutomatica"/>): lo que llega solo
    /// nunca se enseña con un alcance memoizado. Solo se relee si devuelve <c>true</c>; si lanza, tampoco.
    /// </summary>
    protected Task<bool> RevalidarAccesoAntesDeReleerAsync(CancellationToken cancellationToken = default) =>
        Servicios.GetRequiredService<AccesoDeRelecturaAutomatica>().RevalidarAsync(cancellationToken);

    private static bool DebeContenerse(Exception excepcion) =>
        excepcion is not NavigationException;

    private void Contener(Exception excepcion)
    {
        LimiteDeErrores.Registrar(Servicios, excepcion);
        if (FalloDeRaiz)
        {
            return;
        }

        FalloDeRaiz = true;
        StateHasChanged();
    }
}
