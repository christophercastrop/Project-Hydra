using CaeManager.Web.Recursos;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Localization;
using Microsoft.JSInterop;

namespace CaeManager.Web.Components.DesignSystem;

/// <summary>Copia Valor al portapapeles vía clipboard.js y confirma con un Toast.</summary>
public partial class BotonCopiar : ComponentBase, IAsyncDisposable
{
    [Parameter] public string? Valor { get; set; }

    /// <summary>
    /// Alternativa a <see cref="Valor"/> para un dato que no debe cargarse por
    /// adelantado (p. ej. una contraseña: DEC-53/DEC-62 exige que solo se pida
    /// al servidor en el momento de copiarla, nunca como efecto de abrir la
    /// pantalla). Si está presente, el botón se habilita aunque
    /// <see cref="Valor"/> esté vacío, y <c>CopiarAsync</c> lo invoca en vez de
    /// usar <see cref="Valor"/>. Si el resultado llega vacío, no copia nada —
    /// el llamador decide si eso merece su propio Toast.
    /// </summary>
    [Parameter] public Func<Task<string?>>? ValorAsync { get; set; }

    [Parameter] public string Etiqueta { get; set; } = "el valor";
    [Parameter] public string? MensajeExito { get; set; }
    [Parameter] public bool ConfirmarConIcono { get; set; }

    /// <summary>Rótulo del botón. Por defecto «Copiar»; se cambia cuando hay varios en una misma fila y hay que distinguirlos.</summary>
    [Parameter] public string Texto { get; set; } = "Copiar";

    /// <summary>
    /// Nombre accesible del botón cuando <see cref="Texto"/> solo no basta, p. ej. varios «Copiar correo» en una lista
    /// que un lector de pantalla no distinguiría. Sin él, el rótulo visible es el nombre.
    /// </summary>
    [Parameter] public string? NombreAccesible { get; set; }

    /// <summary>
    /// Identificador copiable dentro de una fila de listado (DNI, CIF, matrícula): el propio
    /// dato es el botón —<see cref="Texto"/> lleva el valor—, sin borde ni relleno, con el
    /// texto de apoyo de la fila. El clic copia y no sube a la fila, que al pulsarla abre la
    /// vista rápida. Pide <see cref="NombreAccesible"/> («Copiar el CIF B70005012»).
    /// </summary>
    [Parameter] public bool EnLinea { get; set; }

    /// <summary>
    /// Rótulo al pasar el ratón por un identificador en línea: «Copiar {valor}», como el <c>title</c> de
    /// <c>.copia</c> en las maquetas 360. El nombre accesible sigue siendo <see cref="NombreAccesible"/>.
    /// </summary>
    private string? TituloEnLinea => EnLinea ? Titulo ?? $"Copiar {(string.IsNullOrEmpty(Valor) ? Texto : Valor)}" : null;

    /// <summary>
    /// Con <see cref="EnLinea"/>, añade tras el dato el icono de copiar (<c>.cif-copiable</c> de la maqueta
    /// «Empresa 360»: el valor y el icono, sin el rótulo «Copiar»).
    /// </summary>
    [Parameter] public bool ConIcono { get; set; }

    /// <summary>Rótulo en línea fijo cuando la maqueta nombra el dato en vez del valor (p. ej. «Copiar el CIF»).</summary>
    [Parameter] public string? Titulo { get; set; }

    /// <summary>
    /// Lo escrito en el buscador del listado, para marcar en <see cref="Texto"/> la parte que casa
    /// (<c>TextoResaltado</c>). Solo cambia lo que se ve: lo que se copia sigue saliendo de
    /// <see cref="Valor"/> y el nombre accesible de <see cref="NombreAccesible"/>, los dos íntegros.
    /// </summary>
    [Parameter] public string? TerminoResaltado { get; set; }

    [Inject] private IJSRuntime JsRuntime { get; set; } = default!;
    [Inject] private ToastService ToastService { get; set; } = default!;
    // El texto localizado se pide solo al avisar: quien pinta el botón no necesita registrar la localización.
    [Inject] private IServiceProvider Servicios { get; set; } = default!;

    private static readonly TimeSpan DuracionConfirmacion = TimeSpan.FromMilliseconds(1600);

    // Opcional, como en BotonConEspera: quien pinta el botón no necesita registrar un reloj.
    private TimeProvider Reloj => Servicios.GetService(typeof(TimeProvider)) as TimeProvider ?? TimeProvider.System;

    private IJSObjectReference? _modulo;
    private bool _copiado;
    private CancellationTokenSource? _confirmacion;

    private bool Deshabilitado => ValorAsync is null && string.IsNullOrEmpty(Valor);

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (firstRender)
            _modulo = await JsRuntime.InvokeAsync<IJSObjectReference>("import", "./js/clipboard.js");
    }

    private async Task CopiarAsync()
    {
        // Sin nada que copiar el botón sale deshabilitado; el clic de un botón al que le quitaron `disabled` en el DOM no copia (CWE-602).
        if (Deshabilitado) return;

        // El botón se pinta habilitado antes de que termine de cargar clipboard.js. Un clic tan temprano no copia,
        // pero lo dice. No espera a la carga a propósito: durante la espera la pantalla puede cambiar de ficha y
        // otro botón puede copiar después, y en el portapapeles acabaría un dato distinto del último pulsado.
        if (_modulo is null)
        {
            var comunes = Servicios.GetRequiredService<IStringLocalizer<TextosComunes>>();
            ToastService.Mostrar(comunes["CopiaSinHacer"], TonoToast.Advertencia);
            return;
        }

        try
        {
            // ValorAsync dentro del mismo try que la copia: si es una petición al
            // servidor (el caso de ValorAsync), su fallo se trata igual que un
            // fallo de portapapeles — un Toast, no una excepción escapando del
            // manejador de evento hacia el circuito de Blazor.
            var valor = ValorAsync is not null ? await ValorAsync() : Valor;
            if (string.IsNullOrEmpty(valor)) return;

            await _modulo.InvokeVoidAsync("copiarAlPortapapeles", valor);
            ToastService.Mostrar(MensajeExito ?? $"Se copió {Etiqueta} al portapapeles.", TonoToast.Exito);
            if (ConfirmarConIcono)
            {
                _confirmacion?.Cancel();
                _confirmacion?.Dispose();
                _confirmacion = new();
                _copiado = true;
                _ = RestablecerConfirmacionAsync(_confirmacion.Token);
            }
        }
        catch (Exception)
        {
            // ValorAsync es el caso de un dato que nunca se precarga (la
            // contraseña, DEC-53/DEC-62) — no hay nada visible que ofrecer
            // para copiar a mano. Con Valor, en cambio, todo llamador actual
            // ya lo pinta en pantalla (un <code>, un <p>, un CampoTexto), así
            // que sí es honesto sugerir la selección manual.
            var sugerencia = ValorAsync is null ? " Selecciónalo y cópialo a mano." : string.Empty;
            ToastService.Mostrar($"No se pudo copiar {Etiqueta}.{sugerencia}", TonoToast.Error);
        }
    }

    private async Task RestablecerConfirmacionAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(DuracionConfirmacion, Reloj, token);
            await InvokeAsync(() =>
            {
                if (token.IsCancellationRequested) return;
                _copiado = false;
                StateHasChanged();
            });
        }
        catch (OperationCanceledException) { }
    }

    public async ValueTask DisposeAsync()
    {
        _confirmacion?.Cancel();
        _confirmacion?.Dispose();
        _confirmacion = null;
        if (_modulo is null) return;

        try
        {
            await _modulo.DisposeAsync();
        }
        catch (JSDisconnectedException)
        {
            // El circuito ya se cerró: no hay módulo que liberar.
        }
    }
}
