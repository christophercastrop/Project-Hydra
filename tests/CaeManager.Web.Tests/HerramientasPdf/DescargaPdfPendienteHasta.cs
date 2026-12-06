using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;

namespace CaeManager.Web.Tests.HerramientasPdf;

/// <summary>
/// El navegador que recibe un PDF y nunca termina de leerlo: la llamada JS <c>descargarPdf</c> queda pendiente y solo acaba
/// cuando se cancela el <see cref="CancellationToken"/> que la pantalla le pasó (como haría Blazor en un circuito real).
/// bUnit no hace lo segundo: una llamada pendiente de <c>SetupVoid</c> ignora el token y la corta su propio plazo
/// (<c>DefaultWaitTimeout</c>), de modo que un test que espere «la pantalla corta la descarga» con ella pasa por el plazo
/// de bUnit aunque la pantalla no cortara nada. El resto de llamadas JS van al <see cref="BunitJSInterop"/> de siempre.
/// </summary>
internal sealed class DescargaPdfPendienteHasta : IJSRuntime
{
    private const string ModuloDescarga = "./js/descarga-pdf-unido.js";

    private readonly IJSRuntime _resto;
    private readonly List<CancellationToken> _llamadas = [];

    private DescargaPdfPendienteHasta(IJSRuntime resto) => _resto = resto;

    /// <summary>Tokens con los que la pantalla llamó a <c>descargarPdf</c>, en orden.</summary>
    public IReadOnlyList<CancellationToken> Llamadas
    {
        get
        {
            lock (_llamadas)
                return [.. _llamadas];
        }
    }

    /// <summary>Sustituye el <see cref="IJSRuntime"/> del contexto por este, que delega en bUnit todo menos la descarga.</summary>
    public static DescargaPdfPendienteHasta Instalar(Bunit.BunitContext contexto)
    {
        var descarga = new DescargaPdfPendienteHasta(contexto.JSInterop.JSRuntime);
        contexto.Services.AddSingleton<IJSRuntime>(descarga);
        return descarga;
    }

    public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
        InvokeAsync<TValue>(identifier, CancellationToken.None, args);

    public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
        identifier != "import" || args is not [ModuloDescarga]
            ? _resto.InvokeAsync<TValue>(identifier, cancellationToken, args)
            : cancellationToken.IsCancellationRequested
                ? ValueTask.FromCanceled<TValue>(cancellationToken) // como Blazor: un import con el token ya cancelado no llega al módulo
                : new ValueTask<TValue>((TValue)(object)new Modulo(this));

    private sealed class Modulo(DescargaPdfPendienteHasta descarga) : IJSObjectReference
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            InvokeAsync<TValue>(identifier, CancellationToken.None, args);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            lock (descarga._llamadas)
                descarga._llamadas.Add(cancellationToken);
            var pendiente = new TaskCompletionSource<TValue>(TaskCreationOptions.RunContinuationsAsynchronously);
            cancellationToken.Register(() => pendiente.TrySetCanceled(cancellationToken));
            return new ValueTask<TValue>(pendiente.Task);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
