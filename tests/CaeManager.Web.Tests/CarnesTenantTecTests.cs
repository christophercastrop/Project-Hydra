using Bunit;
using CaeManager.Application.Inbound.CredencialesAcceso.Queries.ObtenerCarnesTec;
using CaeManager.Web.Features.Inbound.TenantTec.Pages;
using CaeManager.Web.Features.Inbound.TenantTec.Servicios;
using CaeManager.Web.Reportes;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using PdfSharp.Fonts;
using PdfSharp.Pdf.IO;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// Tarjeta 40 (AF-04), el carné de los Trabajadores del Tenant TEC: la pantalla lista un carné por Trabajador y Tenant TCE,
/// un carné no disponible no se descarga ni dice por qué, los QR firmados no se pintan en la página y el PDF lleva una página
/// por token. Qué carnés existen lo decide la consulta (Application) y la función de la base (integración, solo en CI).
/// </summary>
public sealed class CarnesTenantTecTests : BunitContext
{
    private const string TokenSecreto = "eyJraWQiOiJrLTEifQ.cuerpo-firmado.firma";
    private static readonly object CandadoFuente = new();

    public CarnesTenantTecTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddLogging();
        lock (CandadoFuente) GlobalFontSettings.FontResolver ??= new EmbeddedFontResolver();
    }

    private sealed class CarnesDoble(IReadOnlyList<CarneTecDto> carnes) : ICarnesTenantTec
    {
        public Task<IReadOnlyList<CarneTecDto>> ListarAsync(CancellationToken ct = default) => Task.FromResult(carnes);
    }

    private static CarneTecDto Carne(string trabajador, string cliente, bool disponible, params string[] tokens) =>
        new(Guid.NewGuid(), Guid.NewGuid(), cliente, Guid.NewGuid(), trabajador, "Soldador", "Montajes Moncayo S.L.",
            ["Planta Zaragoza Norte", "Almacén Plaza"], disponible, disponible ? new DateOnly(2026, 11, 24) : null,
            new DateTime(2026, 11, 23, 8, 30, 0, DateTimeKind.Utc), tokens);

    [Fact]
    public void Lista_un_carne_por_Trabajador_y_Cliente_y_solo_el_disponible_se_descarga()
    {
        Services.AddScoped<ICarnesTenantTec>(_ => new CarnesDoble(
        [
            Carne("Luis Gómez Ara", "Logística Delta Sur", true, TokenSecreto),
            Carne("Luis Gómez Ara", "Frío Industrial Cierzo", false),
        ]));

        var cut = Render<Credenciales>();

        cut.WaitForAssertion(() => cut.FindAll("tbody tr").Should().HaveCount(2));
        var filas = cut.FindAll("tbody tr");
        filas[0].TextContent.Should().Contain("Logística Delta Sur").And.Contain("Planta Zaragoza Norte · Almacén Plaza")
            .And.Contain("Válido hasta");
        filas[0].QuerySelectorAll("button").Should().ContainSingle().Which.TextContent.Should().Contain("Descargar carné");
        filas[1].TextContent.Should().Contain("Frío Industrial Cierzo").And.Contain("No disponible");
        filas[1].QuerySelectorAll("button").Should().BeEmpty("un carné no disponible no se descarga");
        cut.Markup.Should().Contain("Descargar el carné no registra la entrada en el centro");
    }

    [Fact]
    public void Los_QR_firmados_no_se_pintan_en_la_pagina_ni_aparece_la_jerga_interna()
    {
        Services.AddScoped<ICarnesTenantTec>(_ => new CarnesDoble([Carne("Luis Gómez Ara", "Logística Delta Sur", true, TokenSecreto)]));

        var cut = Render<Credenciales>();

        cut.WaitForAssertion(() => cut.FindAll("tbody tr").Should().ContainSingle());
        cut.Markup.Should().NotContain(TokenSecreto).And.NotContain("cuerpo-firmado");
        cut.Find(".contenedor-pagina").TextContent.Should().NotContainAny("Tenant", "TCE", "TEC", "Inbound", "Outbound", "Emitida", "Revocada");
    }

    [Fact]
    public void Sin_carnes_lo_dice_sin_tabla()
    {
        Services.AddScoped<ICarnesTenantTec>(_ => new CarnesDoble([]));

        var cut = Render<Credenciales>();

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Todavía no hay carnés"));
        cut.FindAll("table").Should().BeEmpty();
    }

    [Fact]
    public void Si_la_carga_falla_lo_dice_sin_tabla_ni_detalle_del_error()
    {
        Services.AddScoped<ICarnesTenantTec>(_ => new CarnesQueFalla());

        var cut = Render<Credenciales>();

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("No se han podido cargar los datos"));
        cut.FindAll("table").Should().BeEmpty();
        cut.Markup.Should().NotContain("detalle-interno-del-fallo");
    }

    [Fact]
    public void Descargar_un_carne_disponible_entrega_el_PDF_al_navegador()
    {
        var modulo = JSInterop.SetupModule("./js/descarga-pdf-unido.js");
        modulo.SetupVoid("descargarPdf", _ => true);
        Services.AddScoped<ICarnesTenantTec>(_ => new CarnesDoble([Carne("Luis Gómez Ara", "Logística Delta Sur", true, TokenSecreto)]));

        var cut = Render<Credenciales>();
        cut.WaitForAssertion(() => cut.FindAll("tbody tr button").Should().ContainSingle());
        cut.Find("tbody tr button").Click();

        cut.WaitForAssertion(() => modulo.Invocations["descargarPdf"].Should().ContainSingle());
        cut.FindAll("[role=alert]").Should().BeEmpty();
    }

    [Fact]
    public void En_catalan_los_rotulos_salen_en_catalan_sin_jerga_interna_y_el_no_disponible_no_dice_por_que()
    {
        var anterior = (System.Globalization.CultureInfo.CurrentCulture, System.Globalization.CultureInfo.CurrentUICulture);
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.CurrentUICulture =
                System.Globalization.CultureInfo.GetCultureInfo("ca-ES");
            Services.AddScoped<ICarnesTenantTec>(_ => new CarnesDoble(
            [
                Carne("Luis Gómez Ara", "Logística Delta Sur", true, TokenSecreto),
                Carne("Luis Gómez Ara", "Frío Industrial Cierzo", false),
            ]));

            var cut = Render<Credenciales>();

            cut.WaitForAssertion(() => cut.FindAll("tbody tr").Should().HaveCount(2));
            var texto = cut.Find(".contenedor-pagina").TextContent;
            texto.Should().Contain("Carnets dels meus treballadors").And.Contain("Descarregar carnet").And.Contain("Vàlid fins al");
            texto.Should().NotContainAny("Tenant", "TCE", "TEC", "Inbound", "Outbound", "Emitida", "Revocada");
            cut.FindAll("tbody tr")[1].QuerySelectorAll("button").Should().BeEmpty();
        }
        finally
        {
            (System.Globalization.CultureInfo.CurrentCulture, System.Globalization.CultureInfo.CurrentUICulture) = anterior;
        }
    }

    private sealed class CarnesQueFalla : ICarnesTenantTec
    {
        public Task<IReadOnlyList<CarneTecDto>> ListarAsync(CancellationToken ct = default) =>
            throw new InvalidOperationException("detalle-interno-del-fallo");
    }

    [Fact]
    public void El_PDF_lleva_una_pagina_por_QR_firmado()
    {
        var pdf = GeneradorPdfCarne.Generar(
            Carne("Luis Gómez Ara", "Logística Delta Sur", true, TokenSecreto, TokenSecreto + "-2"),
            new TextosCarnePdf("Carné de acceso", "Empresa", "Puesto", "Centros", "Datos a 23/11/2026", "Válido hasta 24/11/2026",
                "Descargar el carné no registra la entrada."));

        System.Text.Encoding.ASCII.GetString(pdf, 0, 4).Should().Be("%PDF");
        using var documento = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Import);
        documento.PageCount.Should().Be(2);
    }

    [Fact]
    public void No_genera_el_PDF_de_un_carne_no_disponible()
    {
        var generar = () => GeneradorPdfCarne.Generar(Carne("Luis Gómez Ara", "Logística Delta Sur", false),
            new TextosCarnePdf("", "", "", "", "", "", ""));

        generar.Should().Throw<InvalidOperationException>();
    }
}
