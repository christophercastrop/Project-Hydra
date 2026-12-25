using CaeManager.Application.Common;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace CaeManager.Web.Components.Layout;

/// <summary>Un solo turno a la vez. El temporizador no espera dentro del circuito de Blazor.</summary>
internal sealed class CicloRefresco(IServiceProvider servicios, ILogger registro) : IAsyncDisposable
{
    private static readonly TimeSpan PlazoJsListado = TimeSpan.FromSeconds(10);
    private readonly TimeProvider _tiempo = servicios.GetService<TimeProvider>() ?? TimeProvider.System;
    private bool _falloVisibilidadRegistrado;
    // Sin Dispose: no tiene temporizador, y una lectura en vuelo aún consulta su token después de salir.
    private readonly CancellationTokenSource _salida = new();
    private IJSObjectReference? _modulo;
    private PeriodicTimer? _reloj;

    public CancellationToken Token => _salida.Token;

    public void Detener() => _reloj?.Dispose();

    public void Iniciar(Func<Func<Task>, Task> invocar, Func<Task> refrescar)
    {
        _reloj = new PeriodicTimer(TimeSpan.FromSeconds(60), _tiempo);
        _ = EjecutarAsync(_reloj, invocar, refrescar, Token);
    }

    private async Task EjecutarAsync(PeriodicTimer reloj, Func<Func<Task>, Task> invocar, Func<Task> refrescar, CancellationToken ct)
    {
        try
        {
            while (await reloj.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    await invocar(refrescar);
                }
                catch (Exception ex) when (EsFalloDeCarga(ex) || (ex is OperationCanceledException && !ct.IsCancellationRequested))
                {
                    registro.LogWarning("Falló un ciclo de refresco. {Diagnostico}", DiagnosticoExcepcion.Describir(ex));
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (JSDisconnectedException) { }
        catch (Exception ex)
        {
            registro.LogWarning("Se detuvo el refresco periódico. {Diagnostico}", DiagnosticoExcepcion.Describir(ex));
        }
        finally
        {
            reloj.Dispose();
        }
    }

    public static bool EsFalloDeCarga(Exception ex) =>
        ex is not (OperationCanceledException or JSDisconnectedException or NavigationException)
        && !ExcepcionDeCircuitoDesconectado.Es(ex);

    public async Task<bool> PuedeRefrescarAsync(bool esListado)
    {
        var ct = Token;
        try
        {
            if (_modulo is null)
            {
                var js = servicios.GetRequiredService<IJSRuntime>();
                // La campana conserva el plazo predeterminado de JS y su lectura si vence.
                const string ruta = "./js/visibilidad-pagina.js";
                var modulo = esListado
                    ? await InvocarListadoAsync(token => js.InvokeAsync<IJSObjectReference>("import", token, ruta))
                    : await js.InvokeAsync<IJSObjectReference>("import", ruta);
                if (ct.IsCancellationRequested)
                {
                    await modulo.DisposeAsync();
                    return false;
                }
                _modulo = modulo;
            }
            return esListado
                ? await InvocarListadoAsync(token => _modulo.InvokeAsync<bool>("puedeRefrescarListado", token))
                : !await _modulo.InvokeAsync<bool>("estaOculta");
        }
        catch (Exception ex) when (esListado && (ex is JSDisconnectedException || ExcepcionDeCircuitoDesconectado.Es(ex)))
        {
            return false;
        }
        catch (Exception ex) when (esListado && (ex is OperationCanceledException || EsFalloDeCarga(ex)))
        {
            if (!ct.IsCancellationRequested && !_falloVisibilidadRegistrado)
            {
                _falloVisibilidadRegistrado = true;
                registro.LogWarning("No se pudo comprobar la visibilidad del listado. Se reintentará en el siguiente ciclo. {Diagnostico}", DiagnosticoExcepcion.Describir(ex));
            }
            return false;
        }
        catch (Exception ex) when (!esListado && (EsFalloDeCarga(ex)
            || (ex is OperationCanceledException && !ct.IsCancellationRequested)))
        {
            // Si falla la consulta de visibilidad, la campana sigue leyendo como antes.
            return true;
        }
    }

    private async ValueTask<T> InvocarListadoAsync<T>(Func<CancellationToken, ValueTask<T>> invocar)
    {
        using var plazo = new CancellationTokenSource(PlazoJsListado, _tiempo);
        using var espera = CancellationTokenSource.CreateLinkedTokenSource(Token, plazo.Token);
        return await invocar(espera.Token).AsTask().WaitAsync(espera.Token);
    }

    public async ValueTask DisposeAsync()
    {
        if (_salida.IsCancellationRequested) return;
        _salida.Cancel();
        Detener();
        if (_modulo is not null)
        {
            try { await _modulo.DisposeAsync(); }
            catch (JSDisconnectedException) { }
        }
    }
}
