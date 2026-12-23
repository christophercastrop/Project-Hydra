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
    private const string Modulo = "./js/clipboard.js";
    private readonly JsConImportacionRetenida _js;
    private readonly ModuloQueAnota _modulo = new();

    public BotonCopiarImportacionTests()
    {
        _js = new JsConImportacionRetenida(JSInterop.JSRuntime);
        Services.AddSingleton<IJSRuntime>(_js);
        Services.AddSingleton<ToastService>();
        Services.AddLocalization();
        // El aviso de «no se ha copiado» se comprueba con su texto en castellano.
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("es-ES");
    }

    private IReadOnlyList<ToastMensaje> Toasts() => Services.GetRequiredService<ToastService>().Mensajes;

    private void DebeHaberAvisadoDeQueNoCopio() =>
        Toasts().Should().ContainSingle().Which.Should().Match<ToastMensaje>(t =>
            t.Tono == TonoToast.Advertencia && t.Mensaje == "No se ha copiado. Vuelve a pulsar.");

    private static async Task Esperar(SemaphoreSlim senal) =>
        (await senal.WaitAsync(TimeSpan.FromSeconds(10))).Should().BeTrue("la petición tenía que llegar");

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
    public async Task El_boton_se_anuncia_ocupado_solo_mientras_espera()
    {
        var cut = Boton();
        cut.Find("button").HasAttribute("aria-busy").Should().BeFalse();

        var clic = Pulsar(cut);
        cut.Find("button").GetAttribute("aria-busy").Should().Be("true");

        _js.Ultima.SetResult(_modulo);
        await clic;

        cut.WaitForAssertion(() => cut.Find("button").HasAttribute("aria-busy").Should().BeFalse());
    }

    [Fact]
    public async Task Si_la_importacion_no_llega_a_tiempo_avisa_y_el_boton_sigue_vivo()
    {
        var cut = Render<BotonCopiar>(p => p.Add(c => c.Valor, "12345678Z").Add(c => c.Etiqueta, "el DNI")
            .Add(c => c.EsperaMaximaDelModulo, TimeSpan.FromMilliseconds(50)));

        await Pulsar(cut);

        _modulo.Copiados.Should().BeEmpty();
        Toasts().Should().ContainSingle(t => t.Tono == TonoToast.Error && t.Mensaje.StartsWith("No se pudo copiar el DNI."));

        // El límite corto era solo para el primer clic.
        cut.Render(p => p.Add(c => c.EsperaMaximaDelModulo, TimeSpan.FromSeconds(30)));
        _js.Ultima.SetResult(_modulo);
        await Pulsar(cut);

        _modulo.Copiados.Should().Equal("12345678Z");
    }

    [Fact]
    public async Task Si_el_Valor_cambia_mientras_espera_no_copia_ninguno_y_pide_volver_a_pulsar()
    {
        var cut = Boton();
        var clic = Pulsar(cut);

        cut.Render(p => p.Add(c => c.Valor, "87654321X"));
        _js.Ultima.SetResult(_modulo);
        await clic;

        _modulo.Copiados.Should().BeEmpty();
        DebeHaberAvisadoDeQueNoCopio();

        await Pulsar(cut);
        _modulo.Copiados.Should().Equal("87654321X");
    }

    /// <summary>
    /// El caso de los paneles de ficha: el delegado es el mismo método antes y
    /// después, y lee la ficha que haya al ejecutarse.
    /// </summary>
    [Fact]
    public async Task Si_repintan_el_boton_mientras_espera_no_llega_a_pedir_el_valor_de_la_otra_ficha()
    {
        var ficha = "primera";
        var peticiones = 0;
        Func<Task<string?>> leer = () =>
        {
            peticiones++;
            return Task.FromResult<string?>(ficha);
        };
        var cut = Render<BotonCopiar>(p => p.Add(c => c.ValorAsync, leer).Add(c => c.Etiqueta, "la contraseña"));
        var clic = Pulsar(cut);

        ficha = "segunda";
        cut.Render(p => p.Add(c => c.ValorAsync, leer));
        _js.Ultima.SetResult(_modulo);
        await clic;

        peticiones.Should().Be(0);
        _modulo.Copiados.Should().BeEmpty();
        DebeHaberAvisadoDeQueNoCopio();
    }

    [Fact]
    public async Task Si_retiran_el_boton_durante_la_importacion_no_pide_el_valor_y_avisa()
    {
        var peticiones = 0;
        var cut = Render<BotonCopiar>(p => p.Add(c => c.Etiqueta, "la contraseña").Add(c => c.ValorAsync, () =>
        {
            peticiones++;
            return Task.FromResult<string?>("s3cr3t");
        }));
        var clic = Pulsar(cut);

        await DisposeComponentsAsync();
        _js.Ultima.SetResult(_modulo);
        await clic;

        peticiones.Should().Be(0);
        _modulo.Copiados.Should().BeEmpty();
        DebeHaberAvisadoDeQueNoCopio();
    }

    [Fact]
    public async Task Si_el_componente_se_destruye_mientras_espera_no_copia_y_avisa()
    {
        var cut = Boton();
        var clic = Pulsar(cut);

        await DisposeComponentsAsync();
        _js.Ultima.SetResult(_modulo);
        await clic;

        _modulo.Copiados.Should().BeEmpty();
        DebeHaberAvisadoDeQueNoCopio();
        _modulo.Liberado.Should().BeTrue("el módulo que llega tarde no se queda sin soltar");
    }

    [Fact]
    public async Task Si_el_componente_se_destruye_y_la_importacion_falla_avisa_de_que_no_copio()
    {
        var cut = Boton();
        var clic = Pulsar(cut);

        await DisposeComponentsAsync();
        _js.Ultima.SetException(new JSException("no se pudo cargar el módulo"));
        await clic;

        DebeHaberAvisadoDeQueNoCopio();
    }

    [Fact]
    public async Task Si_el_componente_se_destruye_esperando_a_ValorAsync_no_copia_y_avisa()
    {
        var peticion = new PeticionRetenida();
        var cut = Render<BotonCopiar>(p => p.Add(c => c.ValorAsync, peticion.Pedir));
        _js.Ultima.SetResult(_modulo);
        var clic = Pulsar(cut);
        await Esperar(peticion.Pedidas);

        await DisposeComponentsAsync();
        peticion.Respuestas[0].SetResult("s3cr3t");
        await clic;

        _modulo.Copiados.Should().BeEmpty();
        DebeHaberAvisadoDeQueNoCopio();
    }

    /// <summary>Sin valor no hay copia ni aviso añadido, aunque para entonces hayan retirado el botón.</summary>
    [Fact]
    public async Task Si_retiran_el_boton_y_no_hay_valor_no_anade_otro_aviso()
    {
        var peticion = new PeticionRetenida();
        var cut = Render<BotonCopiar>(p => p.Add(c => c.ValorAsync, peticion.Pedir));
        _js.Ultima.SetResult(_modulo);
        var clic = Pulsar(cut);
        await Esperar(peticion.Pedidas);

        await DisposeComponentsAsync();
        peticion.Respuestas[0].SetResult(null);
        await clic;

        _modulo.Copiados.Should().BeEmpty();
        Toasts().Should().BeEmpty();
    }

    /// <summary>El panel repinta el botón sin retirarlo cuando falta el segundo factor.</summary>
    [Fact]
    public async Task Si_repintan_el_boton_y_no_hay_valor_no_anade_otro_aviso()
    {
        var peticion = new PeticionRetenida();
        var cut = Render<BotonCopiar>(p => p.Add(c => c.ValorAsync, peticion.Pedir));
        _js.Ultima.SetResult(_modulo);
        var clic = Pulsar(cut);
        await Esperar(peticion.Pedidas);

        cut.Render(p => p.Add(c => c.ValorAsync, peticion.Pedir));
        peticion.Respuestas[0].SetResult(null);
        await clic;

        _modulo.Copiados.Should().BeEmpty();
        Toasts().Should().BeEmpty();
    }

    [Fact]
    public async Task Si_repintan_el_boton_mientras_llega_el_valor_no_copia_y_avisa()
    {
        var peticion = new PeticionRetenida();
        var cut = Render<BotonCopiar>(p => p.Add(c => c.ValorAsync, peticion.Pedir));
        _js.Ultima.SetResult(_modulo);
        var clic = Pulsar(cut);
        await Esperar(peticion.Pedidas);

        cut.Render(p => p.Add(c => c.ValorAsync, peticion.Pedir));
        peticion.Respuestas[0].SetResult("s3cr3t");
        await clic;

        _modulo.Copiados.Should().BeEmpty();
        DebeHaberAvisadoDeQueNoCopio();
    }

    [Fact]
    public async Task Otra_solicitud_releva_a_la_que_aun_espera_su_valor()
    {
        var peticion = new PeticionRetenida();
        var cut = Render<BotonCopiar>(p => p.Add(c => c.ValorAsync, peticion.Pedir));
        _js.Ultima.SetResult(_modulo);
        var primero = Pulsar(cut);
        await Esperar(peticion.Pedidas);

        cut.Render(p => p.Add(c => c.ValorAsync, peticion.Pedir));
        var segundo = Pulsar(cut);
        await Esperar(peticion.Pedidas);

        peticion.Respuestas[1].SetResult("el de ahora");
        await segundo;
        peticion.Respuestas[0].SetResult("el de antes");
        await primero;

        _modulo.Copiados.Should().Equal("el de ahora");
        Toasts().Should().ContainSingle().Which.Tono.Should().Be(TonoToast.Exito);
    }

    [Fact]
    public async Task Otra_solicitud_releva_a_la_que_aun_espera_la_importacion()
    {
        var cut = Boton();
        var primero = Pulsar(cut);

        cut.Render(p => p.Add(c => c.Valor, "87654321X"));
        var segundo = Pulsar(cut);
        _js.Ultima.SetResult(_modulo);
        await Task.WhenAll(primero, segundo);

        _modulo.Copiados.Should().Equal("87654321X");
        Toasts().Should().ContainSingle().Which.Tono.Should().Be(TonoToast.Exito);
    }

    [Fact]
    public async Task Si_la_escritura_falla_avisa_de_que_no_se_copio()
    {
        _modulo.RetenerEscrituras = true;
        var cut = Boton();
        _js.Ultima.SetResult(_modulo);
        var clic = Pulsar(cut);
        await Esperar(_modulo.Pedidas);

        // Lo que lanza clipboard.js cuando otro botón ha pedido copiar después.
        _modulo.Escrituras[0].SetException(new JSException("hay una petición de copia posterior"));
        await clic;

        Toasts().Should().ContainSingle().Which.Should().Match<ToastMensaje>(t =>
            t.Tono == TonoToast.Error && t.Mensaje == "No se pudo copiar el DNI. Selecciónalo y cópialo a mano.");
    }

    [Fact]
    public async Task El_fallo_de_una_escritura_relevada_no_se_anuncia()
    {
        _modulo.RetenerEscrituras = true;
        var cut = Boton();
        _js.Ultima.SetResult(_modulo);
        var primero = Pulsar(cut);
        await Esperar(_modulo.Pedidas);

        cut.Render(p => p.Add(c => c.Valor, "87654321X"));
        var segundo = Pulsar(cut);
        await Esperar(_modulo.Pedidas);

        _modulo.Escrituras[0].SetException(new JSException("hay una petición de copia posterior"));
        await primero;
        Toasts().Should().BeEmpty();
        cut.Find("button").GetAttribute("aria-busy").Should().Be("true");

        _modulo.Escrituras[1].SetResult();
        await segundo;

        Toasts().Should().ContainSingle().Which.Tono.Should().Be(TonoToast.Exito);
    }

    [Fact]
    public async Task Con_una_escritura_en_curso_un_valor_distinto_tambien_se_copia_y_queda_el_ultimo()
    {
        _modulo.RetenerEscrituras = true;
        var cut = Boton();
        _js.Ultima.SetResult(_modulo);
        var primero = Pulsar(cut);
        await Esperar(_modulo.Pedidas);

        cut.Render(p => p.Add(c => c.Valor, "87654321X"));
        var segundo = Pulsar(cut);
        await Esperar(_modulo.Pedidas);

        _modulo.Copiados.Should().Equal("12345678Z", "87654321X");
        _modulo.Escrituras[0].SetResult();
        await primero;
        Toasts().Should().BeEmpty("la copia relevada no se anuncia");
        cut.Find("button").GetAttribute("aria-busy").Should().Be("true");

        _modulo.Escrituras[1].SetResult();
        await segundo;

        Toasts().Should().ContainSingle(t => t.Tono == TonoToast.Exito);
    }

    [Fact]
    public async Task Si_el_circuito_se_cierra_mientras_espera_no_avisa()
    {
        var cut = Boton();
        var clic = Pulsar(cut);

        await DisposeComponentsAsync();
        _js.Ultima.SetException(new JSDisconnectedException("circuito cerrado"));
        await clic;

        _modulo.Copiados.Should().BeEmpty();
        Toasts().Should().BeEmpty();
    }

    [Fact]
    public async Task Si_queda_deshabilitado_mientras_espera_no_copia_y_avisa()
    {
        var cut = Boton();
        var clic = Pulsar(cut);

        cut.Render(p => p.Add(c => c.Valor, string.Empty));
        cut.Find("button").HasAttribute("disabled").Should().BeTrue();
        _js.Ultima.SetResult(_modulo);
        await clic;

        _modulo.Copiados.Should().BeEmpty();
        DebeHaberAvisadoDeQueNoCopio();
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

    /// <summary>Un ValorAsync cuyas respuestas da la prueba, en el orden que quiera.</summary>
    private sealed class PeticionRetenida
    {
        public List<TaskCompletionSource<string?>> Respuestas { get; } = [];
        public SemaphoreSlim Pedidas { get; } = new(0);

        public Task<string?> Pedir()
        {
            var respuesta = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            Respuestas.Add(respuesta);
            Pedidas.Release();
            return respuesta.Task;
        }
    }

    private sealed class ModuloQueAnota : IJSObjectReference
    {
        public List<string?> Copiados { get; } = [];
        public bool Liberado { get; private set; }
        public bool RetenerEscrituras { get; set; }
        public List<TaskCompletionSource> Escrituras { get; } = [];
        public SemaphoreSlim Pedidas { get; } = new(0);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
        {
            if (identifier != "copiarAlPortapapeles") return default;
            Copiados.Add(args?[0] as string);
            if (!RetenerEscrituras) return default;

            var escritura = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Escrituras.Add(escritura);
            Pedidas.Release();
            return new ValueTask<TValue>(Terminar<TValue>(escritura.Task));
        }

        private static async Task<TValue> Terminar<TValue>(Task escritura)
        {
            await escritura;
            return default!;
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
