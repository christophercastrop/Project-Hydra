using CaeManager.Application.Common;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Components.Layout;
using CaeManager.Web.Components.Workspace;
using Microsoft.AspNetCore.Components;

namespace CaeManager.Web.Features.Inbound.TenantTec.Servicios;

internal sealed class RefrescoListado<T>(
    IServiceProvider servicios, ILogger registro, Func<CancellationToken, Task<IReadOnlyList<T>>> leer,
    Func<bool> ocupado, Action<IReadOnlyList<T>> aplicar) : IAsyncDisposable
{
    private readonly CicloRefresco _ciclo = new(servicios, registro);
    private readonly ITenantActual? _tenant = servicios.GetService<ITenantActual>();
    private readonly NavigationManager _navegacion = servicios.GetRequiredService<NavigationManager>();
    private readonly ContextWorkspaceService? _panel = servicios.GetService<ContextWorkspaceService>();
    private Guid? _tenantInicial;
    private Task _finLectura = Task.CompletedTask;

    public void Iniciar(Func<Func<Task>, Task> invocar)
    {
        _tenantInicial = _tenant?.TenantId;
        _ciclo.Iniciar(invocar, RefrescarAsync);
    }

    public bool CambioDeTenant => _tenant?.TenantId != _tenantInicial;

    // Una descarga o el cierre de una subida puede pedir datos mientras se actualiza la lista.
    // Espera su turno y hace su propia lectura, incluso si la anterior falló.
    public async Task<IReadOnlyList<T>> LeerAsync()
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
            var filas = await leer(ct);
            ct.ThrowIfCancellationRequested();
            if (CambioDeTenant) throw new OperationCanceledException();
            return filas;
        }
        finally
        {
            fin.SetResult();
        }
    }

    private bool Libre(CancellationToken ct) =>
        !ct.IsCancellationRequested && _tenantInicial.HasValue && !CambioDeTenant && !ocupado()
        && _panel?.EstaAbierto != true && !AvisoCambiosSinGuardar.HayCambiosEnCircuito(_navegacion);

    private async Task RefrescarAsync()
    {
        var ct = _ciclo.Token;
        var turno = _finLectura;
        if (!turno.IsCompleted || !Libre(ct) || !await _ciclo.PuedeRefrescarAsync(esListado: true)
            || !Libre(ct) || turno != _finLectura) return;

        var lectura = LeerAsync();
        turno = _finLectura;
        var filas = await lectura;
        if (Libre(ct) && await _ciclo.PuedeRefrescarAsync(esListado: true)
            && Libre(ct) && turno == _finLectura)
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
