using CaeManager.Application.Common;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;

namespace CaeManager.Web.Services;

/// <summary>
/// Filtro de SignalR sobre el hub de Blazor Server (<c>ComponentHub</c>, en <c>/_blazor</c>) que completa el tope de
/// circuitos por usuario de <see cref="AdmisionDelCircuito"/> en lo que el proveedor de autenticación no ve: qué conexión
/// lleva qué circuito, a quién se admitió cada uno antes de que el framework lo traspase, y cuándo deja de poder volver.
/// Singleton: lo comparten todas las conexiones del proceso. Se registra en las <c>HubOptions</c> globales porque
/// <c>ComponentHub</c> es interno del framework; solo actúa si el hub es ese.
///
/// <para>
/// <b>Por qué hace falta</b> (ASP.NET Core 10.0.15, <c>ComponentHub</c> y <c>CircuitRegistry</c>):
/// <list type="number">
/// <item><c>ConnectCircuit</c> traspasa el transporte (<c>ConnectAsync</c> → <c>Client.Transfer</c>), luego instala el
/// principal y llama a <c>SendPendingBatches</c>: si el proveedor deja el circuito anónimo, los renders pendientes de
/// A ya salen hacia la conexión de B. Hay que rechazar la reconexión de otro Actor real antes de llamar al hub.</item>
/// <item><c>ConnectCircuit</c>, a diferencia de <c>StartCircuit</c> y <c>ResumeCircuit</c>, no comprueba si la conexión
/// ya tenía circuito: el anterior se queda en <c>ConnectedCircuits</c> sin conexión que lo retire, contado para
/// siempre. Una conexión con circuito no se conecta a otro.</item>
/// <item>Un circuito reanudado (<c>ResumeCircuit</c>) que se desconecta antes de su primera <c>UpdateRootComponents</c>
/// conserva el estado persistido pendiente; al expirar su retención, <c>PauseAndDisposeCircuitEntry</c> lo descarta
/// sin <c>DisposeAsync</c>, así que su scope nunca se desecha y el hueco no volvía. Lo mismo si la pausa del circuito
/// falla antes de desecharlo. Por eso el hueco se devuelve también aquí: cuando la última conexión que tuvo el
/// circuito se cierra y pasa la retención de circuitos desconectados (más un margen) sin que otra lo reconecte, el
/// circuito ya no está en el registro del framework. A partir de ahí su secreto deja de valer en este filtro, de modo
/// que ningún <c>ConnectCircuit</c> tardío lo recupera sin contar. Si el framework sí lo desechó, la liberación es la
/// misma de <see cref="AdmisionDelCircuito.Liberar"/>, que devuelve el hueco una sola vez.</item>
/// </list>
/// </para>
///
/// <para>
/// Los secretos se comparan tal cual los devolvió <c>StartCircuit</c> o <c>ResumeCircuit</c>: uno que este filtro no
/// emitió (de otro proceso, caducado o codificado de otra forma) se rechaza como si el circuito no existiera, que es lo
/// que el framework contesta para un circuito que ya no tiene. Las invocaciones de una misma conexión van de una en una
/// (<c>MaximumParallelInvocationsPerClient = 1</c>), pero <c>OnDisconnectedAsync</c> puede correr mientras una sigue en
/// vuelo: por eso, si el vínculo se fija con la conexión ya abortada, el vencimiento se programa al fijarlo, y un
/// vencimiento repetido de la misma generación no libera dos veces. El estado compartido va bajo cerrojo.
/// </para>
///
/// <para>
/// <b>El filtro no retiene ningún circuito.</b> Es singleton y vive lo que el proceso: si su mapa, el vínculo de una
/// conexión o un vencimiento programado llevaran la <see cref="AdmisionDelCircuito"/> o el scope, retendrían el grafo
/// entero del circuito (<c>CircuitHost</c>, renderer, componentes, el <c>HttpContext</c> de la conexión) hasta el
/// vencimiento, aunque el framework ya lo hubiera desechado. Por eso guardan solo el <see cref="HuecoDeCircuito"/>
/// (registro de cupo y clave del Actor real) y una referencia débil al scope; el circuito sale del mapa en cuanto
/// devuelve su hueco por cualquier camino, también al desecharse; y los vencimientos se programan sin capturar el
/// <see cref="ExecutionContext"/>.
/// </para>
///
/// <para>
/// <b>Un circuito retirado sin desecharse se desecha aquí.</b> Cuando el vencimiento es el que devuelve el hueco, el
/// framework no desechó el circuito: su scope seguiría vivo con el bucle de revalidación de
/// <see cref="ProveedorAutenticacionRevalidada"/>, que lo mantiene alcanzable y consulta PostgreSQL en cada ciclo. Si la
/// referencia débil aún lo alcanza, el filtro desecha el scope (lo que cancela ese bucle); si ya no lo alcanza, nada lo
/// retenía y no queda bucle que parar. Si el hueco ya lo había devuelto el framework (<c>OnCircuitClosedAsync</c> o el
/// desechado del scope), el filtro no desecha nada.
/// </para>
/// </summary>
public sealed class FiltroCircuitosBlazor(
    IOptions<CircuitOptions> opcionesCircuito,
    ILogger<FiltroCircuitosBlazor> logger,
    TimeProvider? reloj = null) : IHubFilter
{
    /// <summary>Nombre completo de <c>ComponentHub</c>, interno en <c>Microsoft.AspNetCore.Components.Server</c>.</summary>
    public const string NombreDelHubDeBlazor = "Microsoft.AspNetCore.Components.Server.ComponentHub";

    /// <summary>
    /// Tiempo que se espera, además de <see cref="CircuitOptions.DisconnectedCircuitRetentionPeriod"/>, antes de dar por
    /// retirado un circuito desconectado: cubre el salto al grupo de hilos con que la caché de memoria expulsa la entrada.
    /// </summary>
    public static readonly TimeSpan MargenTrasLaRetencion = TimeSpan.FromSeconds(30);

    private static readonly object ClaveDelVinculo = new();

    private readonly Dictionary<string, CircuitoConocido> _conocidos = new(StringComparer.Ordinal);
    private readonly Lock _cerrojo = new();
    private readonly TimeProvider _reloj = reloj ?? TimeProvider.System;

    public async ValueTask<object?> InvokeMethodAsync(
        HubInvocationContext invocationContext, Func<HubInvocationContext, ValueTask<object?>> next)
    {
        if (!EsElHubDeBlazor(invocationContext.Hub))
            return await next(invocationContext);

        return invocationContext.HubMethodName switch
        {
            "StartCircuit" or "ResumeCircuit" => await NacerAsync(invocationContext, next),
            "ConnectCircuit" => await ReconectarAsync(invocationContext, next),
            _ => await next(invocationContext),
        };
    }

    public async Task OnDisconnectedAsync(
        HubLifetimeContext context, Exception? exception, Func<HubLifetimeContext, Exception?, Task> next)
    {
        try
        {
            // El hub pasa antes el circuito a retenido (DisconnectAsync): la retención empieza antes que el plazo de aquí.
            await next(context, exception);
        }
        finally
        {
            if (EsElHubDeBlazor(context.Hub)
                && context.Context.Items.TryGetValue(ClaveDelVinculo, out var valor)
                && valor is Vinculo vinculo)
                Programar(vinculo);
        }
    }

    private async ValueTask<object?> NacerAsync(
        HubInvocationContext contexto, Func<HubInvocationContext, ValueTask<object?>> siguiente)
    {
        var nacimiento = new NacimientoDeCircuito();
        var anterior = NacimientoDeCircuito.Actual;
        NacimientoDeCircuito.Actual = nacimiento;
        object? resultado;
        try
        {
            resultado = await siguiente(contexto);
        }
        finally
        {
            NacimientoDeCircuito.Actual = anterior;
        }

        if (resultado is not string { Length: > 0 } secreto)
        {
            // Sin secreto no hay circuito registrado al que volver: si llegó a admitirse, el hueco no se queda ocupado.
            nacimiento.Hueco?.Devolver();
            return resultado;
        }

        var circuito = new CircuitoConocido(
            secreto, RegistroCircuitosPorUsuario.ClaveDelActorReal(contexto.Context.User), nacimiento.Hueco,
            nacimiento.Ambito);
        lock (_cerrojo)
            _conocidos[secreto] = circuito;

        // Cuando el hueco vuelva por otro camino (OnCircuitClosedAsync, el desechado del scope), el circuito ya no puede
        // volver: sale del mapa en ese momento. Si volvió antes de conocerlo aquí, sale ya.
        if (circuito.Hueco is { } hueco && !hueco.AlDevolver(() => Quitar(circuito)))
            Quitar(circuito);

        // El hub solo admite otro nacimiento en una conexión cuyo circuito ya se desechó (tras PauseCircuit o el fin del
        // circuito, CircuitHost.DisposeAsync deja el handle a nulo): el anterior no puede volver. Se olvida y su hueco
        // vuelve ya (idempotente si el desechado lo devolvió), sin retener su admisión ni su scope hasta un vencimiento.
        if (contexto.Context.Items.TryGetValue(ClaveDelVinculo, out var previo) && previo is Vinculo vinculoAnterior)
            Olvidar(vinculoAnterior.Circuito);

        Ligar(contexto.Context, new Vinculo(circuito, 0));
        return resultado;
    }

    private async ValueTask<object?> ReconectarAsync(
        HubInvocationContext contexto, Func<HubInvocationContext, ValueTask<object?>> siguiente)
    {
        if (contexto.Context.Items.ContainsKey(ClaveDelVinculo))
        {
            // Sin Id de usuario, de circuito ni de conexión, igual que el resto de avisos del tope.
            logger.LogWarning("ConnectCircuit rechazado: la conexión ya tiene un circuito.");
            return false;
        }

        var secreto = contexto.HubMethodArguments is [string texto] ? texto : null;
        var clave = RegistroCircuitosPorUsuario.ClaveDelActorReal(contexto.Context.User);
        CircuitoConocido? circuito;
        bool deOtroActorReal;
        lock (_cerrojo)
        {
            _conocidos.TryGetValue(secreto ?? string.Empty, out circuito);
            deOtroActorReal = circuito is not null && !string.Equals(circuito.Propietario, clave, StringComparison.Ordinal);
            if (circuito is not null && !deOtroActorReal)
                circuito.ReconexionesEnCurso++;
        }

        if (circuito is null)
        {
            logger.LogDebug("ConnectCircuit rechazado: circuito desconocido en este proceso.");
            return false;
        }

        if (deOtroActorReal)
        {
            logger.LogWarning("ConnectCircuit rechazado: el circuito se abrió con otro Actor real.");
            return false;
        }

        object? resultado = null;
        Vinculo? vinculo = null;
        try
        {
            resultado = await siguiente(contexto);
        }
        finally
        {
            lock (_cerrojo)
            {
                circuito.ReconexionesEnCurso--;
                if (resultado is true)
                    vinculo = new Vinculo(circuito, ++circuito.Generacion);
            }
        }

        if (vinculo is not null)
            Ligar(contexto.Context, vinculo);
        return resultado;
    }

    private void Ligar(HubCallerContext conexion, Vinculo vinculo)
    {
        conexion.Items[ClaveDelVinculo] = vinculo;
        // Si la conexión ya se está cerrando, su OnDisconnectedAsync puede haber corrido antes de este vínculo y no
        // programaría nada: se programa aquí. Un segundo vencimiento de la misma generación no libera dos veces.
        if (conexion.ConnectionAborted.IsCancellationRequested)
            Programar(vinculo);
    }

    private void Programar(Vinculo vinculo)
    {
        var plazo = opcionesCircuito.Value.DisconnectedCircuitRetentionPeriod + MargenTrasLaRetencion;
        // Un temporizador de TimeProvider queda enraizado mientras está programado; es de un solo disparo. Sin el
        // ExecutionContext de quien lo programa: llevaría el HttpContext de la conexión y lo que el circuito haya puesto
        // en sus AsyncLocal, enraizados hasta el vencimiento. El vencimiento no necesita nada de ese contexto.
        if (ExecutionContext.IsFlowSuppressed())
        {
            CrearTemporizador(vinculo, plazo);
            return;
        }

        using (ExecutionContext.SuppressFlow())
            CrearTemporizador(vinculo, plazo);
    }

    private void CrearTemporizador(Vinculo vinculo, TimeSpan plazo) =>
        _reloj.CreateTimer(static estado => ((Vencimiento)estado!).Vencer(), new Vencimiento(this, vinculo),
            plazo, Timeout.InfiniteTimeSpan);

    private void Vencer(Vinculo vinculo)
    {
        var circuito = vinculo.Circuito;
        bool reprogramar;
        lock (_cerrojo)
        {
            // Otra conexión lo tomó después de esta: su propio cierre decidirá.
            if (circuito.Generacion != vinculo.Generacion)
                return;

            // La comprobación y la salida del mapa van en el mismo cerrojo: un ConnectCircuit que llegue después ya no
            // encuentra el secreto, y uno que llegó antes está contado en ReconexionesEnCurso.
            reprogramar = circuito.ReconexionesEnCurso > 0;
            if (!reprogramar)
                QuitarDelMapa(circuito);
        }

        if (reprogramar)
        {
            Programar(vinculo);
            return;
        }

        // Solo si es este vencimiento el que devuelve el hueco: entonces el framework no desechó el circuito (si lo
        // hubiera hecho, OnCircuitClosedAsync o el desechado del scope lo habrían devuelto antes). Desecharlo aquí para
        // su bucle de revalidación; si el framework lo está desechando a la vez, el segundo desechado del scope no hace nada.
        if (circuito.Hueco?.Devolver() == true && circuito.Ambito?.TryGetTarget(out var ambito) == true)
            _ = DesecharAsync(ambito);
    }

    private async Task DesecharAsync(IServiceProvider ambito)
    {
        // El desechado del scope se detiene en el primer servicio que lance: si pasa, el bucle de revalidación se corta
        // aparte. El proveedor ya existe en el scope (instaló el principal), así que resolverlo no crea nada.
        AuthenticationStateProvider? proveedor;
        PuertaAccesoDatos? puerta;
        try
        {
            proveedor = ambito.GetService<AuthenticationStateProvider>();
            puerta = ambito.GetService<PuertaAccesoDatos>();
        }
        catch (ObjectDisposedException)
        {
            // El framework lo desechó a la vez que vencía el plazo: no queda nada que desechar.
            return;
        }

        try
        {
            // El mismo orden que el cierre del framework (LiberacionDeAccesoADatosAlCerrarCircuito): cerrar la puerta y
            // esperar a la operación de datos en vuelo antes de desechar el DbContext. Si el renderer sigue vivo (pausa
            // fallida), un componente puede estar consultando con la conexión del circuito.
            if (puerta is not null)
                await puerta.CerrarAsync(LiberacionDeAccesoADatosAlCerrarCircuito.EsperaMaxima);

            switch (ambito)
            {
                case IAsyncDisposable asincrono:
                    await asincrono.DisposeAsync();
                    break;
                case IDisposable desechable:
                    desechable.Dispose();
                    break;
            }
        }
        catch (Exception ex)
        {
            // Solo el tipo: el mensaje de un servicio de pantalla puede arrastrar datos.
            logger.LogWarning("No se pudo desechar el scope de un circuito retirado sin desecharse ({TipoError}).",
                ex.GetType().Name);
            // Cancelar el bucle de RevalidatingServerAuthenticationStateProvider es idempotente.
            (proveedor as IDisposable)?.Dispose();
        }
    }

    /// <summary>Saca el circuito del mapa (su secreto deja de valer) y devuelve su hueco, una sola vez en total.</summary>
    private void Olvidar(CircuitoConocido circuito)
    {
        Quitar(circuito);
        circuito.Hueco?.Devolver();
    }

    private void Quitar(CircuitoConocido circuito)
    {
        lock (_cerrojo)
            QuitarDelMapa(circuito);
    }

    /// <summary>Solo bajo <see cref="_cerrojo"/>.</summary>
    private void QuitarDelMapa(CircuitoConocido circuito)
    {
        if (_conocidos.TryGetValue(circuito.Secreto, out var actual) && ReferenceEquals(actual, circuito))
            _conocidos.Remove(circuito.Secreto);
    }

    private static bool EsElHubDeBlazor(Hub? hub) =>
        string.Equals(hub?.GetType().FullName, NombreDelHubDeBlazor, StringComparison.Ordinal);

    /// <summary>
    /// Lo que el filtro sabe de un circuito. Nada de aquí retiene el circuito: el hueco solo lleva el registro de cupo
    /// y la clave del Actor real, y el scope va por referencia débil.
    /// </summary>
    private sealed class CircuitoConocido(
        string secreto, string? propietario, HuecoDeCircuito? hueco, WeakReference<IServiceProvider>? ambito)
    {
        public string Secreto { get; } = secreto;

        /// <summary>Actor real con que nació (<see cref="RegistroCircuitosPorUsuario.ClaveDelActorReal"/>; nulo sin sesión).</summary>
        public string? Propietario { get; } = propietario;

        public HuecoDeCircuito? Hueco { get; } = hueco;

        /// <summary>Scope del circuito, para desecharlo si el framework lo retira sin hacerlo (ver <see cref="Vencer"/>).</summary>
        public WeakReference<IServiceProvider>? Ambito { get; } = ambito;

        /// <summary>Cuántas veces una conexión lo ha tomado; cambia con cada reconexión que el hub acepta.</summary>
        public int Generacion { get; set; }

        public int ReconexionesEnCurso { get; set; }
    }

    /// <summary>La conexión lleva este circuito desde la generación indicada.</summary>
    private sealed record Vinculo(CircuitoConocido Circuito, int Generacion);

    private sealed class Vencimiento(FiltroCircuitosBlazor filtro, Vinculo vinculo)
    {
        public void Vencer() => filtro.Vencer(vinculo);
    }
}

/// <summary>
/// Enlaza, dentro de una invocación de <c>StartCircuit</c> o <c>ResumeCircuit</c>, el circuito que nace con el
/// <see cref="FiltroCircuitosBlazor"/> que la envuelve: <see cref="AdmisionDelCircuito"/> se apunta aquí al admitirse,
/// en la misma llamada (<c>CircuitFactory.CreateCircuitHostAsync</c> → <c>SetCircuitUser</c>). Como va en un
/// <see cref="AsyncLocal{T}"/>, viaja en el <see cref="ExecutionContext"/> de todo lo que se arranque durante el
/// nacimiento: por eso tampoco lleva la admisión ni el scope, solo el hueco y la referencia débil.
/// </summary>
internal sealed class NacimientoDeCircuito
{
    private static readonly AsyncLocal<NacimientoDeCircuito?> EnCurso = new();

    public static NacimientoDeCircuito? Actual
    {
        get => EnCurso.Value;
        set => EnCurso.Value = value;
    }

    public HuecoDeCircuito? Hueco { get; private set; }

    public WeakReference<IServiceProvider>? Ambito { get; private set; }

    public void Registrar(HuecoDeCircuito hueco, IServiceProvider ambito)
    {
        if (Hueco is not null)
            return;

        Hueco = hueco;
        Ambito = new WeakReference<IServiceProvider>(ambito);
    }
}

/// <summary>
/// Registro del filtro del hub de Blazor, el mismo en <c>Program.cs</c> y en los tests que comprueban que llega a
/// <c>HubOptions&lt;ComponentHub&gt;</c>: Blazor configura las opciones propias de su hub (<c>AddHubOptions</c>) y el
/// filtro se añade a las globales, que <c>HubOptionsSetup&lt;THub&gt;</c> copia en las de cada hub.
/// </summary>
public static class RegistroFiltroCircuitosBlazor
{
    public static IServiceCollection AddFiltroCircuitosBlazor(this IServiceCollection servicios)
    {
        // Singleton: lleva los secretos emitidos y su Actor real.
        servicios.AddSingleton<FiltroCircuitosBlazor>();
        servicios.Configure<HubOptions>(opcionesHub => opcionesHub.AddFilter<FiltroCircuitosBlazor>());
        return servicios;
    }
}
