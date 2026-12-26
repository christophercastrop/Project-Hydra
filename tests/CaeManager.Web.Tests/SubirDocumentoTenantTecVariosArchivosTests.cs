using System.Globalization;
using AngleSharp.Dom;
using Bunit;
using CaeManager.Web.Features.Inbound.TenantTec.Components;
using CaeManager.Web.Features.Inbound.TenantTec.Servicios;
using FluentAssertions;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>
/// «Subir documento» une varios archivos en un solo documento: quien sube confirma antes que son páginas de ese documento, de esa
/// persona o Empresa. La confirmación vale para la lista de archivos y el requerimiento que veía al marcarla.
/// </summary>
public sealed class SubirDocumentoTenantTecVariosArchivosTests : BunitContext
{
    private const string Casilla = "#sub-mismo-documento";
    private const string FaltaConfirmar = "Confirma que los archivos son páginas del mismo documento.";

    private readonly Doble _subida = new();

    public SubirDocumentoTenantTecVariosArchivosTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddLogging();
        Services.AddScoped<ISubidaDocumentoTenantTec>(_ => _subida);
    }

    private static RequerimientoTec Requerimiento(string referencia = "Ana Pérez", EntidadRequerimientoTec entidad = EntidadRequerimientoTec.Trabajador) => new(
        Guid.NewGuid(), "Cliente Uno S.A.", "Formación en altura", "Contratista Uno S.L.", null, entidad,
        referencia, null, "Centro Uno", EstadoRequerimientoTec.PendienteDeSubir, VigenciaRequerimientoTec.SinVigencia, null, 0,
        null, null, null, AccionRequerimientoTec.Subir, AdmiteSubida: true, HayDocumento: false, EsAptitudMedica: false, [], [], []);

    private async Task<IRenderedComponent<SubirDocumento>> AbrirAsync(RequerimientoTec requerimiento, params string[] archivos)
    {
        var cut = Render<SubirDocumento>(p => p.Add(x => x.Requerimiento, requerimiento).Add(x => x.Visible, true));
        Anadir(cut, archivos);
        await cut.FindAll(".sub-campos input")[0].InputAsync("02/01/2024");
        return cut;
    }

    private static void Anadir(IRenderedComponent<SubirDocumento> cut, params string[] archivos) =>
        cut.FindComponent<InputFile>().UploadFiles(archivos.Select(a => InputFileContent.CreateFromText("%PDF", a)).ToArray());

    private static IElement Subir(IRenderedComponent<SubirDocumento> cut) => Boton(cut, "Subir documento");

    private static IElement Boton(IRenderedComponent<SubirDocumento> cut, string texto) =>
        cut.FindAll("[role=dialog] button").First(b => b.TextContent.Trim() == texto && !b.HasAttribute("hidden"));

    private static void DebeFaltarConfirmar(IRenderedComponent<SubirDocumento> cut)
    {
        cut.Find(Casilla).HasAttribute("checked").Should().BeFalse();
        Subir(cut).HasAttribute("disabled").Should().BeTrue();
        Subir(cut).GetAttribute("title").Should().Be(FaltaConfirmar);
    }

    [Theory]
    [InlineData("Ana Pérez", EntidadRequerimientoTec.Trabajador, "es-ES", "Confirmo que los 2 archivos son páginas del mismo documento (Ana Pérez).")]
    [InlineData("Contratista Uno S.L.", EntidadRequerimientoTec.Empresa, "es-ES", "Confirmo que los 2 archivos son páginas del mismo documento (Contratista Uno S.L.).")]
    [InlineData("Ana Pérez", EntidadRequerimientoTec.Trabajador, "ca-ES", "Confirmo que els 2 arxius són pàgines del mateix document (Ana Pérez).")]
    public async Task La_casilla_nombra_a_la_persona_o_Empresa_del_requerimiento(string referencia, EntidadRequerimientoTec entidad, string cultura, string texto)
    {
        var anterior = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(cultura);
        try
        {
            var cut = await AbrirAsync(Requerimiento(referencia, entidad), "uno.pdf", "dos.pdf");

            cut.Find("label[for=sub-mismo-documento]").TextContent.Trim().Should().Be(texto);
        }
        finally
        {
            CultureInfo.CurrentUICulture = anterior;
        }
    }

    [Fact]
    public async Task Con_varios_archivos_no_se_puede_subir_hasta_confirmar_que_son_un_mismo_documento()
    {
        var cut = await AbrirAsync(Requerimiento(), "uno.pdf", "dos.pdf");

        DebeFaltarConfirmar(cut);
        cut.Find(".sub-comprobaciones").TextContent.Should().Contain(FaltaConfirmar);
        await Subir(cut).ClickAsync();
        _subida.Recibida.Should().BeNull();

        await cut.Find(Casilla).ChangeAsync(true);

        cut.Find(".sub-comprobaciones").TextContent.Should().NotContain(FaltaConfirmar);
        Subir(cut).HasAttribute("disabled").Should().BeFalse();
        await Subir(cut).ClickAsync();
        _subida.Recibida!.Archivos.Select(a => a.NombreArchivo).Should().Equal("uno.pdf", "dos.pdf");
    }

    [Fact]
    public async Task Con_un_solo_archivo_no_hay_nada_que_confirmar()
    {
        var cut = await AbrirAsync(Requerimiento(), "uno.pdf");

        cut.FindAll(Casilla).Should().BeEmpty();
        await Subir(cut).ClickAsync();
        _subida.Recibida!.Archivos.Should().ContainSingle();
    }

    [Theory]
    [InlineData("anadir")]
    [InlineData("Quitar")]
    [InlineData("Mover después")]
    public async Task Cambiar_la_lista_de_archivos_exige_confirmar_otra_vez(string cambio)
    {
        var cut = await AbrirAsync(Requerimiento(), "uno.pdf", "dos.pdf", "tres.pdf");
        await cut.Find(Casilla).ChangeAsync(true);
        Subir(cut).HasAttribute("disabled").Should().BeFalse("control: confirmado, se puede subir");

        if (cambio == "anadir")
            Anadir(cut, "cuatro.pdf");
        else
            await Boton(cut, cambio).ClickAsync();

        DebeFaltarConfirmar(cut);
    }

    [Fact]
    public async Task Quitar_archivos_hasta_dejar_uno_y_anadir_otro_no_conserva_la_confirmacion()
    {
        var cut = await AbrirAsync(Requerimiento(), "uno.pdf", "dos.pdf");
        await cut.Find(Casilla).ChangeAsync(true);

        await Boton(cut, "Quitar").ClickAsync();
        cut.FindAll(Casilla).Should().BeEmpty();
        Anadir(cut, "tres.pdf");

        DebeFaltarConfirmar(cut);
    }

    [Fact]
    public async Task La_confirmacion_no_pasa_al_requerimiento_siguiente()
    {
        var cut = await AbrirAsync(Requerimiento(), "uno.pdf", "dos.pdf");
        await cut.Find(Casilla).ChangeAsync(true);

        cut.Render(p => p.Add(x => x.Requerimiento, Requerimiento("Luis Gómez")));
        Anadir(cut, "uno.pdf", "dos.pdf");
        await cut.FindAll(".sub-campos input")[0].InputAsync("02/01/2024");

        cut.Find("label[for=sub-mismo-documento]").TextContent.Should().Contain("Luis Gómez");
        DebeFaltarConfirmar(cut);
    }

    private sealed class Doble : ISubidaDocumentoTenantTec
    {
        public SolicitudSubidaTec? Recibida { get; private set; }

        public bool Disponible => true;

        public Task<RespuestaSubidaTec> SubirAsync(SolicitudSubidaTec solicitud, CancellationToken ct = default)
        {
            Recibida = solicitud;
            return Task.FromResult(new RespuestaSubidaTec(ResultadoSubidaTec.Subido));
        }
    }
}
