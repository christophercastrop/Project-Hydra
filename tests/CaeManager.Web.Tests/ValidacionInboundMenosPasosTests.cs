using Bunit;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Inbound.Validacion;
using CaeManager.Web.Features.Inbound.Validacion.Components;
using CaeManager.Web.Features.Inbound.Validacion.Pages;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>Rechazar y validar con menos pasos.</summary>
public partial class ValidacionInboundTests
{
    private IRenderedComponent<ValidacionDocumento> Detalle(DocumentoAValidar? documento = null)
    {
        _servicio.Documento = RespuestaValidacion<DocumentoAValidar>.Correcta(documento ?? SinSugerencia());
        _servicio.Veredicto = RespuestaValidacion<VeredictoRegistrado>.Correcta(
            new VeredictoRegistrado(Guid.NewGuid(), VeredictoValidacion.Rechazado));
        return RenderDetalle(IdA);
    }

    private static DocumentoAValidar SinSugerencia() => Documento(IdA) with
    {
        MotivoRechazoSugerido = string.Empty,
        FaltaSugerida = string.Empty,
        ExplicacionSugerida = string.Empty,
    };

    private static Task Atajo(IRenderedComponent<ValidacionDocumento> cut, string tecla) =>
        cut.InvokeAsync(() => cut.FindComponent<AtajosValidacion>().Instance.RecibirAtajo(tecla));

    private static AngleSharp.Dom.IElement Boton(IRenderedComponent<ValidacionDocumento> cut, string texto) =>
        cut.FindAll("button").Single(b => b.TextContent.Trim() == texto);

    private static string Explicacion(IRenderedComponent<ValidacionDocumento> cut) =>
        cut.Find("#vd-explicacion-rechazo").GetAttribute("value") ?? string.Empty;

    private static string[] Elegidos(IRenderedComponent<ValidacionDocumento> cut) =>
        cut.FindAll("[data-motivo][aria-pressed=true]").Select(b => b.GetAttribute("data-motivo")!).ToArray();

    [Theory]
    [InlineData("")]
    [InlineData("Un motivo que no está en la lista")]
    public async Task Sin_motivo_sugerido_valido_no_hay_ninguno_elegido_y_no_se_envia(string sugerido)
    {
        var cut = Detalle(SinSugerencia() with { MotivoRechazoSugerido = sugerido });

        await Pulsar(cut, "Rechazar documento");

        Elegidos(cut).Should().BeEmpty();
        Explicacion(cut).Should().BeEmpty();
        Boton(cut, "Rechazar documento").HasAttribute("disabled").Should().BeTrue();

        // Ni por atajo, aun con explicación escrita.
        cut.Find("#vd-explicacion-rechazo").Input("Falta algo.");
        await Atajo(cut, "r");

        _servicio.Llamadas.Should().BeEmpty();
    }

    [Fact]
    public async Task El_motivo_sugerido_valido_llega_elegido()
    {
        var cut = Detalle(SinSugerencia() with { MotivoRechazoSugerido = "Datos erróneos" });

        await Pulsar(cut, "Rechazar documento");

        Elegidos(cut).Should().Equal("Datos erróneos");
        Boton(cut, "Rechazar documento").HasAttribute("disabled").Should().BeFalse();
        Explicacion(cut).Should().Be("Los datos no coinciden con la ficha. Revisa el nombre y el DNI o el CIF.");
    }

    [Theory]
    [InlineData(1, "Documento ilegible", "No se lee bien. Sube una copia completa y nítida.")]
    [InlineData(2, "Documento equivocado", "Este archivo no es Aptitud médica. Sube el que se pide.")]
    [InlineData(3, "Datos erróneos", "Los datos no coinciden con la ficha. Revisa el nombre y el DNI o el CIF.")]
    [InlineData(4, "Fuera de vigencia", "El documento está vencido. Sube uno en vigor.")]
    [InlineData(5, "Firma o sello ausente", "Falta la firma o el sello. Sube el documento firmado.")]
    [InlineData(6, "Formato no admitido", "Sube el documento en PDF.")]
    [InlineData(7, "Otro", "")]
    public async Task Elegir_un_motivo_por_su_numero_rellena_la_explicacion_y_lleva_el_foco_al_texto(int numero, string motivo, string texto)
    {
        var modulo = JSInterop.SetupModule("./js/atajos-validacion-inbound.js");
        modulo.Mode = JSRuntimeMode.Loose;
        var cut = Detalle();
        await Pulsar(cut, "Rechazar documento");

        await Atajo(cut, numero.ToString());

        Elegidos(cut).Should().Equal(motivo);
        Explicacion(cut).Should().Be(texto);
        cut.Find($"[data-motivo='{motivo}']").QuerySelector("kbd")!.TextContent.Should().Be(numero.ToString());
        modulo.Invocations.Should().Contain(i => i.Identifier == "enfocarAlFinal" && (string)i.Arguments[0]! == "vd-explicacion-rechazo");
        cut.FindAll("[data-motivo]").Should().OnlyContain(b => b.HasAttribute("data-lleva-al-texto"),
            "hasta que llega el foco, el navegador guarda lo que se teclea en vez de tomarlo por atajos");
        _servicio.Llamadas.Should().BeEmpty("elegir el motivo no rechaza");
    }

    [Fact]
    public async Task Cambiar_de_motivo_sustituye_el_texto_propuesto_y_no_pisa_el_retocado()
    {
        var cut = Detalle();
        await Pulsar(cut, "Rechazar documento");
        await cut.Find("[data-motivo='Documento ilegible']").ClickAsync(new());

        await cut.Find("[data-motivo='Formato no admitido']").ClickAsync(new());
        Explicacion(cut).Should().Be("Sube el documento en PDF.");

        cut.Find("#vd-explicacion-rechazo").Input("Sube el PDF original, no una foto.");
        await cut.Find("[data-motivo='Fuera de vigencia']").ClickAsync(new());

        Explicacion(cut).Should().Be("Sube el PDF original, no una foto.");
        Elegidos(cut).Should().Equal("Fuera de vigencia");
    }

    [Fact]
    public async Task Los_numeros_no_eligen_nada_fuera_del_rechazo()
    {
        var cut = Detalle();

        await Atajo(cut, "1");

        cut.FindAll("[data-motivo], textarea").Should().BeEmpty();
        _servicio.Llamadas.Should().BeEmpty();
    }

    [Theory]
    [InlineData("Rechazar documento")]
    [InlineData("Marcar incompleto")]
    public async Task Esc_con_texto_escrito_pregunta_antes_de_descartar(string accion)
    {
        var cut = Detalle();
        await Pulsar(cut, accion);
        cut.Find("textarea").Input("Falta la segunda página.");

        await Atajo(cut, "Escape");

        cut.Markup.Should().Contain("¿Descartar cambios?");
        cut.Find("textarea").GetAttribute("value").Should().Be("Falta la segunda página.");
        await Pulsar(cut, "Seguir editando");
        cut.Markup.Should().NotContain("¿Descartar cambios?");
        cut.Find("textarea").GetAttribute("value").Should().Be("Falta la segunda página.");

        await Atajo(cut, "Escape");
        await Pulsar(cut, "Descartar cambios");

        cut.FindAll("textarea").Should().BeEmpty();
        _servicio.Llamadas.Should().BeEmpty();
    }

    [Fact]
    public async Task Esc_con_el_texto_propuesto_intacto_cierra_sin_preguntar()
    {
        var cut = Detalle();
        await Pulsar(cut, "Rechazar documento");
        await Atajo(cut, "1");

        await Atajo(cut, "Escape");

        cut.Markup.Should().NotContain("¿Descartar cambios?");
        cut.FindAll("textarea").Should().BeEmpty();
    }

    [Theory]
    [InlineData(false, "Validar documento", "Intro para validar, Esc para cancelar.")]
    [InlineData(true, "Cancelar", "Esc para cancelar.")]
    public async Task El_dialogo_de_validar_abre_con_el_foco_segun_se_pueda_deshacer(bool certificado, string conFoco, string ayuda)
    {
        var documento = Documento(IdA, ResultadoLectura.ConError) with { SoloConclusionAptitud = certificado };
        var cut = Detalle(documento);
        if (certificado) ElegirConclusion(cut, "Apto");

        await Pulsar(cut, "Validar documento");

        var dialogo = cut.Find("[role=dialog]");
        dialogo.QuerySelectorAll("[data-foco-inicial]").Should().ContainSingle().Which.TextContent.Trim().Should().Be(conFoco);
        dialogo.QuerySelectorAll("[data-confirma]").Should().ContainSingle("Espacio no lo pulsa")
            .Which.TextContent.Trim().Should().Be("Validar documento");
        var texto = dialogo.QuerySelector("p.vd-mut")!.TextContent.Trim();
        if (certificado) texto.Should().Be("Pulsa «Validar documento» para confirmar o Esc para cancelar.");
        else texto.Should().Be(ayuda);
    }

    [Fact]
    public async Task El_certificado_ofrece_las_tres_conclusiones_sin_ninguna_elegida_y_V_reabre_el_dialogo()
    {
        var cut = Detalle(Documento(IdA) with { SoloConclusionAptitud = true });

        var opciones = cut.FindAll("#vd-conclusion input[type=radio]");
        opciones.Select(o => o.GetAttribute("value")).Should().Equal("Apto", "AptoConRestricciones", "NoApto");
        cut.FindAll("#vd-conclusion input[checked]").Should().BeEmpty();
        cut.FindAll("#vd-conclusion label").Select(l => l.TextContent.Trim()).Should().Equal("Apto", "Apto con restricciones", "No apto");
        Boton(cut, "Validar documento").HasAttribute("disabled").Should().BeTrue();

        ElegirConclusion(cut, "AptoConRestricciones");
        await Atajo(cut, "v");
        cut.FindAll("[role=dialog]").Should().ContainSingle();
        await Atajo(cut, "Escape");
        cut.FindAll("[role=dialog]").Should().BeEmpty();
        await Atajo(cut, "v");

        cut.FindAll("[role=dialog]").Should().ContainSingle();
        _servicio.Llamadas.Should().BeEmpty();
    }
}
