using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Components.Layout;
using CaeManager.Web.Components.Workspace;
using Microsoft.AspNetCore.Components;

namespace CaeManager.Web.Features.Inbound.TenantTec.Servicios;

internal sealed class RefrescoListado<T>(
    IServiceProvider servicios, ILogger registro, Func<CancellationToken, Task<IReadOnlyList<T>>> leer,
    Func<bool> ocupado, Action<IReadOnlyList<T>> aplicar, Action retirar) : IAsyncDisposable
{
    private readonly CicloRefresco _ciclo = new(servicios, registro);
    private readonly ITenantActual? _tenant = servicios.GetService<ITenantActual>();
    private readonly NavigationManager _navegacion = servicios.GetRequiredService<NavigationManager>();
    private readonly ContextWorkspaceService? _panel = servicios.GetService<ContextWorkspaceService>();
    private Guid? _tenantInicial;
    private Task _finLectura = Task.CompletedTask;
    private int _intervalo;
    private int _minutosPorSaltar;
    private bool _huboLecturaCorrecta;

    public bool SinAcceso { get; private set; }
    public bool AnunciarRetirada => SinAcceso && _huboLecturaCorrecta;

    public void Iniciar(Func<Func<Task>, Task> invocar)
    {
        _tenantInicial = _tenant?.TenantId;
        _ciclo.Iniciar(invocar, RefrescarAsync);
    }

    public bool CambioDeTenant => _tenant?.TenantId != _tenantInicial;

    // Una descarga o el cierre de una subida puede pedir datos mientras se actualiza la lista.
    // Espera su turno y hace su propia lectura, incluso si la anterior falló.
    public async Task<IReadOnlyList<T>> LeerAsync(Func<CancellationToken, Task<IReadOnlyList<T>>>? lectura = null)
    {
        var ct = _ciclo.Token;
        var anterior = _finLectura;
        var fin = new TaskCompletionSource();
        _finLectura = fin.Task;
        try
        {
            await anterior;
            ct.ThrowIfCancellationRequested();
            if (CambioDeTenant) throw new OperationCanceledException();
            if (SinAcceso) return [];
            var filas = await (lectura ?? leer)(ct);
            ct.ThrowIfCancellationRequested();
            if (CambioDeTenant) throw new OperationCanceledException();
            _huboLecturaCorrecta = true;
            _intervalo = _minutosPorSaltar = 0;
            return filas;
        }
        catch (Exception ex) when (EsDenegacion(ex) || CambioDeTenant)
        {
            RetirarListado(ex);
            return [];
        }
        finally
        {
            fin.SetResult();
        }
    }

    internal static bool EsDenegacion(Exception ex) =>
        ex is ActoExcluidoDelEncargoException or AccesoListadoDenegadoException;

    // También se retira si se abrió un detalle mientras se leía.
    private void RetirarListado(Exception? denegacion = null)
    {
        if (SinAcceso || _ciclo.Token.IsCancellationRequested) return;
        SinAcceso = true;
        _ciclo.Detener();
        retirar();
        if (denegacion is not null && EsDenegacion(denegacion))
            registro.LogWarning(denegacion, "Se retiró el listado por falta de permiso.");
    }

    // Una sola entrada por racha, incluso si empezó en la carga inicial. El reloj sigue contando
    // minutos y solo se espacian las lecturas automáticas (1, 2, 4 y 8 minutos).
    public void RegistrarFallo(Exception ex, bool automatico)
    {
        if (_intervalo == 0)
        {
            if (automatico) registro.LogWarning(ex, "Falló la lectura periódica del listado.");
            else registro.LogError(ex, "No se ha podido cargar el listado.");
        }
        _intervalo = _intervalo == 0 ? 1 : Math.Min(8, _intervalo * 2);
        _minutosPorSaltar = _intervalo - 1;
    }

    public bool ConservaContexto()
    {
        if (CambioDeTenant) RetirarListado();
        return !SinAcceso && !_ciclo.Token.IsCancellationRequested;
    }

    private bool Libre(CancellationToken ct)
    {
        return ConservaContexto() && !ct.IsCancellationRequested && _tenantInicial.HasValue && !ocupado()
            && _panel?.EstaAbierto != true && !AvisoCambiosSinGuardar.HayCambiosEnCircuito(_navegacion);
    }

    private async Task RefrescarAsync()
    {
        var ct = _ciclo.Token;
        if (!Libre(ct)) return;
        if (_minutosPorSaltar > 0)
        {
            _minutosPorSaltar--;
            return;
        }

        var turno = _finLectura;
        if (!turno.IsCompleted) return;
        var visible = await _ciclo.PuedeRefrescarAsync(esListado: true);
        if (!Libre(ct) || !visible || turno != _finLectura) return;

        var lectura = LeerAsync();
        turno = _finLectura;
        IReadOnlyList<T> filas;
        try
        {
            filas = await lectura;
        }
        catch (Exception ex)
        {
            // Una excepción del lector no acredita la desconexión del circuito de Blazor.
            if (ct.IsCancellationRequested) return;
            RegistrarFallo(ex, automatico: true);
            return;
        }
        if (!Libre(ct)) return;
        visible = await _ciclo.PuedeRefrescarAsync(esListado: true);
        if (Libre(ct) && visible && turno == _finLectura)
            aplicar(filas);
    }

    public static bool Iguales(IReadOnlyList<T> anteriores, IReadOnlyList<T> nuevas, Func<T, T, bool> iguales)
    {
        if (anteriores.Count != nuevas.Count) return false;
        for (var i = 0; i < anteriores.Count; i++)
            if (!iguales(anteriores[i], nuevas[i])) return false;
        return true;
    }

    public ValueTask DisposeAsync() => _ciclo.DisposeAsync();
}
