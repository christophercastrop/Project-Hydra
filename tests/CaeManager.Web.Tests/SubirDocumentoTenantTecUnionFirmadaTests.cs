using AngleSharp.Dom;
using Bunit;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Inbound.TenantTec.Components;
using CaeManager.Web.Features.Inbound.TenantTec.Servicios;
using FluentAssertions;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>
/// «Subir documento» del Tenant TEC, cuando unir los archivos pierde una firma electrónica: el formulario solo envía la
/// confirmación si ha enseñado el aviso de esos mismos archivos y nada ha cambiado desde entonces.
/// </summary>
public sealed class SubirDocumentoTenantTecUnionFirmadaTests : BunitContext
{
    private const string Aviso = "Aviso de prueba.";
    private const string Confirmacion = "confirmacion-de-prueba";
    private static readonly RespuestaSubidaTec Avisa = new(ResultadoSubidaTec.Error, Mensaje: Aviso, ConfirmacionUnion: Confirmacion);

    private readonly Doble _subida = new();

    public SubirDocumentoTenantTecUnionFirmadaTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddLogging();
        Services.AddScoped<ISubidaDocumentoTenantTec>(_ => _subida);
    }

    private sealed class Doble : ISubidaDocumentoTenantTec
    {
        public Queue<Task<RespuestaSubidaTec>> Respuestas { get; } = new();
        public List<string?> Confirmaciones { get; } = [];
        public bool Disponible => true;

        public Task<RespuestaSubidaTec> SubirAsync(SolicitudSubidaTec solicitud, CancellationToken ct = default)
        {
            Confirmaciones.Add(solicitud.ConfirmacionUnion);
            return Respuestas.Count > 0 ? Respuestas.Dequeue() : Task.FromResult(Avisa);
        }
    }

    private static RequerimientoTec Requerimiento(Guid id) => new(
        id, "Cliente Uno S.A.", "Formación en altura", "Contratista Uno S.L.", null, EntidadRequerimientoTec.Trabajador,
        "Ana Pérez", null, "Centro Uno", EstadoRequerimientoTec.PendienteDeSubir, VigenciaRequerimientoTec.SinVigencia, null, 0,
        null, null, null, AccionRequerimientoTec.Subir, AdmiteSubida: true, HayDocumento: false, EsAptitudMedica: false, [], [], []);

    private static async Task RellenarAsync(IRenderedComponent<SubirDocumento> cut)
    {
        cut.FindComponent<InputFile>().UploadFiles(
            InputFileContent.CreateFromText("%PDF", "uno.pdf"), InputFileContent.CreateFromText("%PDF", "dos.pdf"));
        await cut.FindAll(".sub-campos input")[0].InputAsync("02/01/2024");
        await ConfirmarMismoDocumentoAsync(cut);
    }

    // Con varios archivos no se envía sin confirmar que son un mismo documento, y cambiar la lista retira la confirmación.
    private static async Task ConfirmarMismoDocumentoAsync(IRenderedComponent<SubirDocumento> cut) => await cut.Find("#sub-mismo-documento").ChangeAsync(true);

    private async Task<IRenderedComponent<SubirDocumento>> AbrirAsync()
    {
        var cut = Render<SubirDocumento>(p => p.Add(x => x.Requerimiento, Requerimiento(Guid.NewGuid())).Add(x => x.Visible, true));
        await RellenarAsync(cut);
        return cut;
    }

    private static IElement Boton(IRenderedComponent<SubirDocumento> cut, string texto) =>
        cut.FindAll("[role=dialog] button").First(b => b.TextContent.Trim() == texto && !b.HasAttribute("disabled"));

    private static async Task SubirAsync(IRenderedComponent<SubirDocumento> cut) => await Boton(cut, "Subir documento").ClickAsync();

    private static void DebeAvisar(IRenderedComponent<SubirDocumento> cut) =>
        cut.WaitForAssertion(() => cut.Find("[role=dialog] [role=alert]").TextContent.Should().Contain(Aviso));

    [Fact]
    public async Task Repetir_el_envio_tras_ver_el_aviso_lo_confirma()
    {
        var cut = await AbrirAsync();

        await SubirAsync(cut);
        DebeAvisar(cut);
        await SubirAsync(cut);

        _subida.Confirmaciones.Should().Equal(null, Confirmacion);
    }

    [Theory]
    [InlineData("quitar")]
    [InlineData("ordenar")]
    [InlineData("añadir")]
    public async Task Cambiar_los_archivos_olvida_el_aviso(string cambio)
    {
        var cut = await AbrirAsync();
        await SubirAsync(cut);
        DebeAvisar(cut);

        switch (cambio)
        {
            case "quitar":
                await Boton(cut, "Quitar").ClickAsync();
                break;
            case "ordenar":
                await Boton(cut, "Mover después").ClickAsync();
                break;
            default:
                cut.FindComponent<InputFile>().UploadFiles(InputFileContent.CreateFromText("%PDF", "tres.pdf"));
                break;
        }

        // Al quitar queda un solo archivo y ya no hay nada que confirmar.
        if (cambio != "quitar")
            await ConfirmarMismoDocumentoAsync(cut);
        await SubirAsync(cut);

        _subida.Confirmaciones.Should().Equal(null, null);
    }

    [Fact]
    public async Task Otro_resultado_entre_medias_olvida_el_aviso()
    {
        _subida.Respuestas.Enqueue(Task.FromResult(Avisa));
        _subida.Respuestas.Enqueue(Task.FromResult(new RespuestaSubidaTec(ResultadoSubidaTec.Error, Mensaje: "Servidor ocupado.")));
        _subida.Respuestas.Enqueue(Task.FromException<RespuestaSubidaTec>(new InvalidOperationException()));
        var cut = await AbrirAsync();

        await SubirAsync(cut);
        DebeAvisar(cut);
        await SubirAsync(cut);
        await SubirAsync(cut);
        await SubirAsync(cut);

        _subida.Confirmaciones.Should().Equal(null, Confirmacion, null, null);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Un_aviso_que_llega_con_el_formulario_cerrado_no_confirma_nada_al_repetir(bool otroRequerimiento)
    {
        var enCurso = new TaskCompletionSource<RespuestaSubidaTec>();
        _subida.Respuestas.Enqueue(enCurso.Task);
        var cut = await AbrirAsync();
        var primeraAccion = SubirAsync(cut);
        await cut.WaitForStateAsync(() => _subida.Confirmaciones.Count > 0);

        await cut.InvokeAsync(() => cut.FindComponent<DrawerFormulario>().Instance.VisibleChanged.InvokeAsync(false));
        cut.Render(p => p.Add(x => x.Visible, false));
        cut.Render(p =>
        {
            if (otroRequerimiento)
                p.Add(x => x.Requerimiento, Requerimiento(Guid.NewGuid()));
            p.Add(x => x.Visible, true);
        });
        await cut.InvokeAsync(() => enCurso.SetResult(Avisa));
        await primeraAccion;
        cut.WaitForAssertion(() => cut.FindAll("[role=dialog] input[type=file]").Should().Contain(i => !i.HasAttribute("disabled")));
        cut.FindAll(".sub-archivos li").Should().BeEmpty("el formulario se cerró y vuelve a empezar");
        await RellenarAsync(cut);

        await SubirAsync(cut);

        _subida.Confirmaciones.Should().Equal(null, null);
        DebeAvisar(cut);
    }

    [Fact]
    public async Task Cambiar_de_requerimiento_con_el_aviso_a_la_vista_lo_olvida()
    {
        var cut = await AbrirAsync();
        await SubirAsync(cut);
        DebeAvisar(cut);

        cut.Render(p => p.Add(x => x.Requerimiento, Requerimiento(Guid.NewGuid())));
        await RellenarAsync(cut);
        await SubirAsync(cut);

        _subida.Confirmaciones.Should().Equal(null, null);
    }
}
