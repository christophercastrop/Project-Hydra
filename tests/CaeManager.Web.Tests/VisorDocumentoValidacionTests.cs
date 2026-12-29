using Bunit;
using CaeManager.Web.Features.Inbound.Validacion;
using CaeManager.Web.Features.Inbound.Validacion.Components;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>
/// El visor del original en la pantalla «Validación»: una petición por documento mostrado, un certificado que no se pide solo y
/// un fallo que se reconoce por lo que dice el servidor, no por el evento load del iframe. Las cabeceras y el acceso los prueban
/// <see cref="ArchivoValidacionInboundEndpointsTests"/>; que el navegador pinta el PDF no lo prueba bUnit.
/// </summary>
public class VisorDocumentoValidacionTests : BunitContext
{
    private const string Url = "/inbound/validacion/contratos/c/documentos/d/archivo?apertura=a";
    private const string NoSeHaPodido = "No se ha podido mostrar el documento. Descárgalo para revisarlo.";

    private readonly AperturasValidacionInbound _aperturas = new();
    private readonly RelojConPlazos _reloj = new();
    private int _vueltas;

    public VisorDocumentoValidacionTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddSingleton(_aperturas);
        Services.AddSingleton<TimeProvider>(_reloj);
    }

    private IRenderedComponent<VisorDocumentoValidacion> Visor(bool esCertificado = false) =>
        Render<VisorDocumentoValidacion>(p => p.Add(v => v.Url, Url).Add(v => v.TipoDocumento, "Aptitud médica")
            .Add(v => v.EsCertificado, esCertificado).Add(v => v.OnVolverADecision, () => _vueltas++));

    private static string Direccion(IRenderedComponent<VisorDocumentoValidacion> cut) => cut.Find("iframe").GetAttribute("src")!;

    private static Guid IdDelVisor(IRenderedComponent<VisorDocumentoValidacion> cut)
    {
        var direccion = Direccion(cut);
        return Guid.Parse(direccion[(direccion.IndexOf("&visor=", StringComparison.Ordinal) + "&visor=".Length)..direccion.IndexOf('#')]);
    }

    private Task Avisar(IRenderedComponent<VisorDocumentoValidacion> cut, EntregaAlVisor entrega)
    {
        var visor = IdDelVisor(cut);
        return cut.InvokeAsync(() => _aperturas.AvisarAlVisor(visor, entrega));
    }

    [Theory]
    [InlineData(false, true, true)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, true, true)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    public async Task Solo_la_persona_confirma_tras_la_entrega_completa_y_la_carga(bool imagen, bool cargado, bool entregaPrimero)
    {
        var modulo = JSInterop.SetupModule("./js/visor-validacion-inbound.js");
        modulo.Setup<bool>("contenidoVisible", llamada => Equals(llamada.Arguments[1], imagen)).SetResult(cargado);
        var cut = Visor();
        var visor = IdDelVisor(cut);
        var autor = Guid.NewGuid();
        var apertura = Guid.NewGuid();
        var documento = Guid.NewGuid();
        var huella = new string('b', 64);
        var terminar = _aperturas.PrepararVisor(visor, autor, apertura, documento, huella);
        var inicio = imagen ? EntregaAlVisor.ImagenEmpezada : EntregaAlVisor.Empezada;
        await cut.InvokeAsync(() => _aperturas.AvisarAlVisor(visor, inicio, huella));
        if (entregaPrimero) terminar();
        cut.FindAll(".vdv-lectura").Should().BeEmpty();
        _aperturas.Visualizacion(autor, apertura, documento, huella).Should().BeNull();
        await cut.Find("iframe").TriggerEventAsync("onload", EventArgs.Empty);
        if (!entregaPrimero)
        {
            cut.FindAll(".vdv-lectura").Should().BeEmpty();
            await cut.InvokeAsync(terminar);
        }
        _aperturas.Visualizacion(autor, apertura, documento, huella).Should().BeNull();
        cut.FindAll("[role=alert]").Count.Should().Be(cargado ? 0 : 1);
        if (!cargado)
        {
            cut.FindAll(".vdv-lectura").Should().BeEmpty();
            _aperturas.ConfirmarLectura(visor, huella).Should().BeFalse();
            return;
        }

        await cut.InvokeAsync(() => _reloj.Avanzar(VisorDocumentoValidacion.PlazoDeCarga));
        cut.Find(".vdv-lectura").TextContent.Should().Contain("No podemos comprobar si se ve bien");
        cut.Find(".vdv-lectura button").Click();
        _aperturas.Visualizacion(autor, apertura, documento, huella).Should().NotBeNull();
        cut.Find(".vdv-lectura [role=status]").TextContent.Should().Contain("Has confirmado");
        IdDelVisor(cut).Should().Be(visor);
    }

    [Fact]
    public async Task Pide_la_direccion_de_la_descarga_una_vez_y_no_la_cambia_aunque_se_vuelva_a_pintar()
    {
        var cut = Visor();

        var direccion = Direccion(cut);
        direccion.Should().StartWith(Url + "&visor=")
            .And.EndWith("#navpanes=0&view=FitH", "el lector abre sin miniaturas y al ancho, y eso no viaja al servidor");
        cut.Find("iframe").GetAttribute("title").Should().Be("Aptitud médica");
        cut.Find("[role=status]").TextContent.Should().Be("Cargando documento…", "hasta que el servidor empieza a entregar, el marco va tapado");

        await Avisar(cut, EntregaAlVisor.Empezada);
        cut.FindAll("[role=status]").Should().BeEmpty();
        cut.Render(p => p.Add(v => v.Url, Url).Add(v => v.TipoDocumento, "Otro rótulo"));
        await cut.Find("iframe").TriggerEventAsync("onload", EventArgs.Empty);
        await cut.InvokeAsync(() => _reloj.Avanzar(VisorDocumentoValidacion.PlazoDeCarga));

        Direccion(cut).Should().Be(direccion);
        cut.FindAll("[role=alert]").Should().BeEmpty("ya se estaba entregando: ni el load ni el plazo dicen lo contrario");
    }

    [Fact]
    public void Un_certificado_no_se_pide_hasta_pulsar_Ver_certificado()
    {
        var cut = Visor(esCertificado: true);

        cut.FindAll("iframe").Should().BeEmpty("no hay petición: tampoco apertura registrada");
        cut.FindAll("button").Select(b => b.TextContent.Trim()).Should().Equal("Ver certificado");

        cut.Find("button").Click();

        Direccion(cut).Should().StartWith(Url + "&visor=");
        cut.FindAll("button").Select(b => b.TextContent.Trim()).Should().Equal("Volver a la decisión");
        JSInterop.VerifyFocusAsyncInvoke();
    }

    /// <summary>Un 404 dispara el mismo load que el documento: sin entrega del servidor, es un fallo.</summary>
    [Theory]
    [InlineData("load sin entrega")]
    [InlineData("plazo")]
    [InlineData("no se incrusta")]
    [InlineData("cortada")]
    public async Task Si_no_se_puede_mostrar_lo_dice_retira_el_marco_y_un_aviso_tardio_no_lo_devuelve(string fallo)
    {
        var cut = Visor();
        var visor = IdDelVisor(cut);

        switch (fallo)
        {
            case "load sin entrega":
                await cut.Find("iframe").TriggerEventAsync("onload", EventArgs.Empty);
                break;
            case "plazo":
                await cut.InvokeAsync(() => _reloj.Avanzar(VisorDocumentoValidacion.PlazoDeCarga - TimeSpan.FromSeconds(1)));
                cut.FindAll("[role=alert]").Should().BeEmpty();
                await cut.InvokeAsync(() => _reloj.Avanzar(TimeSpan.FromSeconds(1)));
                break;
            case "no se incrusta":
                await Avisar(cut, EntregaAlVisor.NoSeIncrusta);
                break;
            default:
                await Avisar(cut, EntregaAlVisor.Empezada);
                await Avisar(cut, EntregaAlVisor.Cortada);
                break;
        }

        await cut.WaitForAssertionAsync(() => cut.Find("[role=alert]").TextContent.Should().Be(NoSeHaPodido));
        cut.FindAll("iframe").Should().BeEmpty();

        await cut.InvokeAsync(() => _aperturas.AvisarAlVisor(visor, EntregaAlVisor.Empezada));
        cut.FindAll("iframe").Should().BeEmpty("volver a crearlo sería otra petición");
        cut.Find("[role=alert]").TextContent.Should().Be(NoSeHaPodido);
    }

    [Fact]
    public void Sin_lector_de_PDF_en_el_navegador_no_se_pide_nada_y_se_ofrece_la_descarga()
    {
        JSInterop.SetupModule("./js/visor-validacion-inbound.js").Setup<bool>("sinLectorDePdf").SetResult(true);

        var cut = Visor();

        cut.FindAll("iframe").Should().BeEmpty();
        cut.Find("[role=alert]").TextContent.Should().Be(NoSeHaPodido);
    }

    /// <summary>«Ver certificado» deja de existir al pulsarlo: el foco pasa a la raíz, que no cambia con el estado.</summary>
    [Fact]
    public void El_foco_no_se_pierde_aunque_el_certificado_no_se_pueda_mostrar()
    {
        JSInterop.SetupModule("./js/visor-validacion-inbound.js").Setup<bool>("sinLectorDePdf").SetResult(true);
        var cut = Visor(esCertificado: true);

        cut.Find("button").Click();

        cut.Find("[role=alert]").Closest(".vdv")!.GetAttribute("tabindex").Should().Be("-1");
        JSInterop.VerifyFocusAsyncInvoke();
    }

    [Fact]
    public void El_boton_que_sigue_al_visor_devuelve_a_la_decision()
    {
        var cut = Visor();

        cut.Find("button.vdv-volver").Click();

        _vueltas.Should().Be(1);
        cut.Find(".vdv-hueco + .vdv-volver").Should().NotBeNull("es lo primero que se alcanza con Tab al salir del marco");
    }
}
