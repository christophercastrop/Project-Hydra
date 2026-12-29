using Bunit;
using CaeManager.Web.Features.Inbound.Validacion.Components;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;

namespace CaeManager.Web.Tests;

/// <summary>
/// La pantalla puede pedir el foco antes de que el navegador haya cargado el módulo de <see cref="AtajosValidacion"/>: se
/// atiende lo último pedido en cuanto llega.
/// </summary>
public class AtajosValidacionFocoPendienteTests : BunitContext
{
    [Fact]
    public async Task El_foco_pedido_antes_de_que_llegue_el_modulo_se_atiende_una_vez_al_llegar()
    {
        var importacion = new TaskCompletionSource<IJSObjectReference>();
        var modulo = new ObjetoJsFalso();
        Services.AddSingleton<IJSRuntime>(new RuntimeFalso(importacion.Task));
        var cut = Render<AtajosValidacion>();

        await cut.InvokeAsync(() => cut.Instance.LlevarAlFormularioAsync("vd-formulario-rechazo"));
        await cut.InvokeAsync(() => cut.Instance.LlevarAlFormularioAsync("vd-formulario-incompleto"));
        modulo.Llamadas.Should().BeEmpty();
        await cut.InvokeAsync(() => importacion.SetResult(modulo));

        cut.WaitForAssertion(() => modulo.Llamadas.Should()
            .Equal("registrarAtajosValidacion", "llevarAlFormulario:vd-formulario-incompleto"));
        await cut.InvokeAsync(() => cut.Instance.EnfocarAlFinalAsync("vd-explicacion-incompleto"));
        modulo.Llamadas.Skip(2).Should().Equal("enfocarAlFinal:vd-explicacion-incompleto");
    }

    private sealed class RuntimeFalso(Task<IJSObjectReference> importacion) : IJSRuntime
    {
        public async ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => (TValue)await importacion;

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            InvokeAsync<TValue>(identifier, args);
    }

    private sealed class ObjetoJsFalso : IJSObjectReference
    {
        public List<string> Llamadas { get; } = [];

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
        {
            Llamadas.Add(args is [string id] ? $"{identifier}:{id}" : identifier);
            return ValueTask.FromResult(typeof(TValue) == typeof(IJSObjectReference) ? (TValue)(object)new ObjetoJsFalso() : default!);
        }

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            InvokeAsync<TValue>(identifier, args);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
