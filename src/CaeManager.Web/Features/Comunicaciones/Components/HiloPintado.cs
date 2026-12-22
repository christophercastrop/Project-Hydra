using CaeManager.Application.Comunicaciones.Queries.ObtenerConversacionPorId;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;

namespace CaeManager.Web.Features.Comunicaciones.Components;

/// <summary>
/// Dice qué versión del hilo tiene de verdad delante quien lo mira. Va junto a los mensajes, sin pintar nada: cada dibujado suyo
/// lleva el mismo hilo que ellos y su <c>OnAfterRender</c> llega cuando el navegador confirma ese dibujado, en el mismo orden.
///
/// <para>
/// Por eso es una cola: con dos dibujados sin confirmar, la confirmación del primero solo dice que se ve el primero. Guardar el
/// último daría por vista una respuesta que aún no ha llegado a la pantalla.
/// </para>
/// </summary>
public sealed class HiloPintado : ComponentBase
{
    private readonly Queue<ConversacionDetalleDto> _sinConfirmar = new();

    [Parameter, EditorRequired] public ConversacionDetalleDto Detalle { get; set; } = null!;

    /// <summary>Un delegado y no un <c>EventCallback</c>: solo se anota, no hay que volver a pintar la página.</summary>
    [Parameter, EditorRequired] public Action<ConversacionDetalleDto> OnPintado { get; set; } = null!;

    protected override void BuildRenderTree(RenderTreeBuilder builder) => _sinConfirmar.Enqueue(Detalle);

    protected override void OnAfterRender(bool firstRender)
    {
        if (_sinConfirmar.TryDequeue(out var pintado)) OnPintado(pintado);
    }
}