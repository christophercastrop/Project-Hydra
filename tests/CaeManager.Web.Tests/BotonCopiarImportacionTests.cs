using System.Globalization;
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
    private readonly JsConImportacionRetenida _js = new();
    private readonly ModuloQueAnota _modulo = new();

    public BotonCopiarImportacionTests()
    {
        Services.AddSingleton<IJSRuntime>(_js);
        Services.AddSingleton<ToastService>();
        Services.AddLocalization();
    }

    private IReadOnlyList<ToastMensaje> Toasts() => Services.GetRequiredService<ToastService>().Mensajes;

    private static Task Pulsar(IRenderedComponent<BotonCopiar> cut) => cut.Find("button").ClickAsync(new MouseEventArgs());

    [Theory]
    [InlineData("es-ES", "No se ha copiado. Vuelve a pulsar.")]
    [InlineData("ca-ES", "No s'ha copiat. Torna a prémer.")]
    public async Task Un_clic_antes_de_cargar_avisa_y_el_siguiente_copia(string cultura, string aviso)
    {
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(cultura);
        var cut = Render<BotonCopiar>(p => p.Add(c => c.Valor, "12345678Z").Add(c => c.Etiqueta, "el DNI"));

        await Pulsar(cut);

        Toasts().Should().ContainSingle().Which.Should().Match<ToastMensaje>(t =>
            t.Tono == TonoToast.Advertencia && t.Mensaje == aviso);

        // Sin continuaciones asíncronas, el botón ya tiene el módulo cuando vuelve InvokeAsync.
        await cut.InvokeAsync(() => _js.Importacion.SetResult(_modulo));
        _modulo.Copiados.Should().BeEmpty("el clic temprano no se guarda para después");

        await Pulsar(cut);

        _modulo.Copiados.Should().Equal("12345678Z");
        Toasts().Should().ContainSingle(t => t.Tono == TonoToast.Exito && t.Mensaje.Contains("el DNI"));
    }

    [Fact]
    public async Task Un_clic_antes_de_cargar_no_pide_el_valor_al_servidor()
    {
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("es-ES");
        var peticiones = 0;
        var cut = Render<BotonCopiar>(p => p
            .Add(c => c.Etiqueta, "la contraseña")
            .Add(c => c.ValorAsync, () =>
            {
                peticiones++;
                return Task.FromResult<string?>("valor de prueba");
            }));

        await Pulsar(cut);

        Toasts().Should().ContainSingle(t => t.Tono == TonoToast.Advertencia);

        await cut.InvokeAsync(() => _js.Importacion.SetResult(_modulo));
        peticiones.Should().Be(0, "terminar de cargar tampoco pide el valor del clic temprano");
        _modulo.Copiados.Should().BeEmpty();
    }

    private sealed class JsConImportacionRetenida : IJSRuntime
    {
        public TaskCompletionSource<IJSObjectReference> Importacion { get; } = new();

        public async ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
        {
            identifier.Should().Be("import");
            return (TValue)await Importacion.Task;
        }

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            InvokeAsync<TValue>(identifier, args);
    }

    private sealed class ModuloQueAnota : IJSObjectReference
    {
        public List<string?> Copiados { get; } = [];

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
        {
            identifier.Should().Be("copiarAlPortapapeles");
            Copiados.Add((string?)args![0]);
            return ValueTask.FromResult<TValue>(default!);
        }

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            InvokeAsync<TValue>(identifier, args);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
