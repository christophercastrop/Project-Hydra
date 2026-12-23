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

    /// <summary>Cuánto espera un clic a que cargue clipboard.js antes de avisar de que no se pudo copiar.</summary>
    [Parameter] public TimeSpan EsperaMaximaDelModulo { get; set; } = TimeSpan.FromSeconds(10);

    [Inject] private IJSRuntime JsRuntime { get; set; } = default!;
    [Inject] private ToastService ToastService { get; set; } = default!;
    // El texto localizado se pide solo al avisar: quien pinta el botón no necesita registrar la localización.
    [Inject] private IServiceProvider Servicios { get; set; } = default!;

    private IJSObjectReference? _modulo;
    private Task<IJSObjectReference>? _importacion;
    private int _asignaciones;
    private (string? Valor, Func<Task<string?>>? ValorAsync, int Asignaciones)? _enCurso;
    private int _turno;
    private bool _destruido;
    private bool _copiado;
    private CancellationTokenSource? _confirmacion;

    private bool Deshabilitado => ValorAsync is null && string.IsNullOrEmpty(Valor);

    protected override void OnParametersSet() => _asignaciones++;

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!firstRender) return;

        try
        {
            await ImportarModuloAsync();
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or OperationCanceledException)
        {
            // Aquí solo se adelanta la carga: el clic vuelve a pedirla y, si
            // falla, avisa. Dejar escapar la excepción tumbaría el circuito.
            // El navegador puede recordar el fallo de una misma dirección; en
            // ese caso el aviso se repite hasta recargar la página.
        }
    }

    /// <summary>La importación en curso o ya terminada; si la anterior falló, empieza otra.</summary>
    private Task<IJSObjectReference> ImportarModuloAsync()
    {
        if (_importacion is null || _importacion.IsFaulted || _importacion.IsCanceled)
            _importacion = ImportarAsync();
        return _importacion;
    }

    private async Task<IJSObjectReference> ImportarAsync()
    {
        var modulo = await JsRuntime.InvokeAsync<IJSObjectReference>("import", "./js/clipboard.js");
        _modulo = modulo;
        // Llegó con el componente ya destruido: DisposeAsync no lo vio y hay que soltarlo aquí.
        if (_destruido) await LiberarModuloAsync();
        return modulo;
    }

    private async Task CopiarAsync()
    {
        // Lo pulsado, antes de la primera espera: durante ella un repintado puede
        // reutilizar este componente para otra ficha.
        var (valor, valorAsync, etiqueta, mensajeExito, asignaciones) = (Valor, ValorAsync, Etiqueta, MensajeExito, _asignaciones);
        var solicitud = (valor, valorAsync, valorAsync is null ? 0 : asignaciones);

        // Sin nada que copiar el botón sale deshabilitado; el clic de un botón al que le quitaron `disabled` en el DOM no copia (CWE-602).
        // Solo se ignora la repetición de lo que ya se está copiando: otra solicitud la releva, y manda la última.
        if (Deshabilitado || _enCurso == solicitud) return;
        _enCurso = solicitud;
        var turno = ++_turno;

        try
        {
            // El botón se pinta habilitado antes de que termine la importación:
            // un clic temprano la espera en vez de perderse.
            var modulo = await ImportarModuloAsync().WaitAsync(EsperaMaximaDelModulo);
            if (turno != _turno) return;

            // Con ValorAsync basta que el padre haya vuelto a pintar el botón: un
            // método que lee la ficha actual es el mismo delegado para la
            // anterior y la siguiente, así que compararlo no distingue nada.
            var haCambiado = Valor != valor
                || (ValorAsync is null) != (valorAsync is null)
                || (valorAsync is not null && _asignaciones != asignaciones);
            if (_destruido || Deshabilitado || haCambiado)
            {
                AvisarSinCopiar();
                return;
            }

            // ValorAsync dentro del mismo try que la copia: si es una petición al
            // servidor (el caso de ValorAsync), su fallo se trata igual que un
            // fallo de portapapeles — un Toast, no una excepción escapando del
            // manejador de evento hacia el circuito de Blazor.
            if (valorAsync is not null)
            {
                valor = await valorAsync();
                if (turno != _turno) return;

                // Sin valor no hay copia y el botón no añade aviso: llega así cuando
                // no hay nada guardado o falta el segundo factor. También si la
                // pantalla cambió de ficha mientras tanto, y entonces puede que no
                // se avise de nada.
                if (string.IsNullOrEmpty(valor)) return;
                if (_destruido || _asignaciones != asignaciones)
                {
                    AvisarSinCopiar();
                    return;
                }
            }

            await modulo.InvokeVoidAsync("copiarAlPortapapeles", valor);
            if (turno != _turno) return;
            ToastService.Mostrar(mensajeExito ?? $"Se copió {etiqueta} al portapapeles.", TonoToast.Exito);
            if (ConfirmarConIcono)
            {
                _confirmacion?.Cancel();
                _confirmacion?.Dispose();
                _confirmacion = new();
                _copiado = true;
                _ = RestablecerConfirmacionAsync(_confirmacion.Token);
            }
        }
        catch (JSDisconnectedException)
        {
            // El circuito se cerró: no hay a quién avisar.
        }
        catch (Exception)
        {
            // Relevada por otra pulsación: lo que se diga es el resultado de la última.
            if (turno != _turno) return;

            // Retirado mientras esperaba: ya no hay botón ni dato que seleccionar a mano.
            if (_destruido)
            {
                AvisarSinCopiar();
                return;
            }

            // ValorAsync es el caso de un dato que nunca se precarga (la
            // contraseña, DEC-53/DEC-62) — no hay nada visible que ofrecer
            // para copiar a mano. Con Valor, en cambio, todo llamador actual
            // ya lo pinta en pantalla (un <code>, un <p>, un CampoTexto), así
            // que sí es honesto sugerir la selección manual.
            var sugerencia = valorAsync is null ? " Selecciónalo y cópialo a mano." : string.Empty;
            ToastService.Mostrar($"No se pudo copiar {etiqueta}.{sugerencia}", TonoToast.Error);
        }
        finally
        {
            if (turno == _turno) _enCurso = null;
        }
    }

    private void AvisarSinCopiar()
    {
        try
        {
            var comunes = Servicios.GetRequiredService<IStringLocalizer<TextosComunes>>();
            ToastService.Mostrar(comunes["CopiaSinHacer"], TonoToast.Advertencia);
        }
        catch (ObjectDisposedException)
        {
            // La sesión de la pantalla ya se cerró: no hay a quién avisar.
        }
    }

    private async Task RestablecerConfirmacionAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(1600), token);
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
        _destruido = true;
        _confirmacion?.Cancel();
        _confirmacion?.Dispose();
        _confirmacion = null;
        await LiberarModuloAsync();
    }

    private async ValueTask LiberarModuloAsync()
    {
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
