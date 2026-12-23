using Bunit;
using CaeManager.Web.Components.DesignSystem;
using FluentAssertions;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;

namespace CaeManager.Web.Tests;

/// <summary>
/// El botón se pinta habilitado antes de que termine la importación de
/// clipboard.js. Aquí la importación se retiene a mano para pulsar mientras
/// sigue en curso.
/// </summary>
public class BotonCopiarImportacionTests : BunitContext
{
    private const string Modulo = "./js/clipboard.js";
    private readonly JsConImportacionRetenida _js;
    private readonly ModuloQueAnota _modulo = new();

    public BotonCopiarImportacionTests()
    {
        _js = new JsConImportacionRetenida(JSInterop.JSRuntime);
        Services.AddSingleton<IJSRuntime>(_js);
        Services.AddSingleton<ToastService>();
    }

    private IReadOnlyList<ToastMensaje> Toasts() => Services.GetRequiredService<ToastService>().Mensajes;

    private IRenderedComponent<BotonCopiar> Boton() =>
        Render<BotonCopiar>(p => p.Add(c => c.Valor, "12345678Z").Add(c => c.Etiqueta, "el DNI"));

    private static Task Pulsar(IRenderedComponent<BotonCopiar> cut) => cut.Find("button").ClickAsync(new MouseEventArgs());

    [Fact]
    public async Task El_clic_con_la_importacion_en_curso_la_espera_y_copia_al_terminar()
    {
        var cut = Boton();

        var clic = Pulsar(cut);

        clic.IsCompleted.Should().BeFalse("el clic espera la importación en curso");
        _modulo.Copiados.Should().BeEmpty();
        Toasts().Should().BeEmpty();

        _js.Ultima.SetResult(_modulo);
        await clic;

        _modulo.Copiados.Should().Equal("12345678Z");
        Toasts().Should().ContainSingle(t => t.Tono == TonoToast.Exito && t.Mensaje.Contains("el DNI"));
        _js.Importaciones.Should().Be(1, "el clic no lanza una segunda importación mientras hay una en curso");
    }

    [Fact]
    public async Task Si_la_importacion_en_curso_falla_el_clic_avisa_del_error_y_el_siguiente_reintenta()
    {
        var cut = Boton();

        var clic = Pulsar(cut);
        _js.Ultima.SetException(new JSException("no se pudo cargar el módulo"));
        await clic;

        _modulo.Copiados.Should().BeEmpty();
        Toasts().Should().ContainSingle().Which.Should().Match<ToastMensaje>(t =>
            t.Tono == TonoToast.Error && t.Mensaje == "No se pudo copiar el DNI. Selecciónalo y cópialo a mano.");

        var reintento = Pulsar(cut);
        _js.Ultima.SetResult(_modulo);
        await reintento;

        _js.Importaciones.Should().Be(2);
        _modulo.Copiados.Should().Equal("12345678Z");
    }

    [Fact]
    public async Task Si_el_componente_se_destruye_mientras_espera_no_copia_ni_avisa()
    {
        var cut = Boton();
        var clic = Pulsar(cut);

        await DisposeComponentsAsync();
        _js.Ultima.SetResult(_modulo);
        await clic;

        _modulo.Copiados.Should().BeEmpty();
        Toasts().Should().BeEmpty();
        _modulo.Liberado.Should().BeTrue("el módulo que llega tarde no se queda sin soltar");
    }

    [Fact]
    public async Task Si_el_componente_se_destruye_y_la_importacion_falla_tampoco_avisa()
    {
        var cut = Boton();
        var clic = Pulsar(cut);

        await DisposeComponentsAsync();
        _js.Ultima.SetException(new JSException("no se pudo cargar el módulo"));
        await clic;

        Toasts().Should().BeEmpty();
    }

    [Fact]
    public async Task Si_el_componente_se_destruye_esperando_a_ValorAsync_no_copia_ni_avisa()
    {
        var valor = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cut = Render<BotonCopiar>(p => p.Add(c => c.ValorAsync, () => valor.Task));
        _js.Ultima.SetResult(_modulo);
        var clic = Pulsar(cut);

        await DisposeComponentsAsync();
        valor.SetResult("s3cr3t");
        await clic;

        _modulo.Copiados.Should().BeEmpty();
        Toasts().Should().BeEmpty();
    }

    [Fact]
    public async Task Si_queda_deshabilitado_mientras_espera_no_copia_ni_avisa()
    {
        var cut = Boton();
        var clic = Pulsar(cut);

        cut.Render(p => p.Add(c => c.Valor, string.Empty));
        cut.Find("button").HasAttribute("disabled").Should().BeTrue();
        _js.Ultima.SetResult(_modulo);
        await clic;

        _modulo.Copiados.Should().BeEmpty();
        Toasts().Should().BeEmpty();
    }

    [Fact]
    public async Task Dos_clics_durante_la_espera_copian_una_sola_vez()
    {
        var peticiones = 0;
        var cut = Render<BotonCopiar>(p => p.Add(c => c.ValorAsync, () =>
        {
            peticiones++;
            return Task.FromResult<string?>("s3cr3t");
        }));

        var primero = Pulsar(cut);
        var segundo = Pulsar(cut);
        _js.Ultima.SetResult(_modulo);
        await Task.WhenAll(primero, segundo);

        peticiones.Should().Be(1);
        _modulo.Copiados.Should().Equal("s3cr3t");
        Toasts().Should().ContainSingle();
    }

    /// <summary>Delega en el tiempo de ejecución de bUnit salvo la importación de clipboard.js, que retiene.</summary>
    private sealed class JsConImportacionRetenida(IJSRuntime real) : IJSRuntime
    {
        public TaskCompletionSource<IJSObjectReference> Ultima { get; private set; } = default!;
        public int Importaciones { get; private set; }

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            EsImportacion(identifier, args) ? Esperar<TValue>() : real.InvokeAsync<TValue>(identifier, args);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            EsImportacion(identifier, args) ? Esperar<TValue>() : real.InvokeAsync<TValue>(identifier, cancellationToken, args);

        private static bool EsImportacion(string identifier, object?[]? args) =>
            identifier == "import" && args is [Modulo, ..];

        private ValueTask<TValue> Esperar<TValue>()
        {
            Importaciones++;
            Ultima = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return new ValueTask<TValue>(Convertir<TValue>(Ultima.Task));
        }

        private static async Task<TValue> Convertir<TValue>(Task<IJSObjectReference> importacion) =>
            (TValue)await importacion;
    }

    private sealed class ModuloQueAnota : IJSObjectReference
    {
        public List<string?> Copiados { get; } = [];
        public bool Liberado { get; private set; }

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
        {
            if (identifier == "copiarAlPortapapeles") Copiados.Add(args?[0] as string);
            return default;
        }

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            InvokeAsync<TValue>(identifier, args);

        public ValueTask DisposeAsync()
        {
            Liberado = true;
            return default;
        }
    }
}
