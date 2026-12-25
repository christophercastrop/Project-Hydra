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

    private static void Rellenar(IRenderedComponent<SubirDocumento> cut)
    {
        cut.FindComponent<InputFile>().UploadFiles(
            InputFileContent.CreateFromText("%PDF", "uno.pdf"), InputFileContent.CreateFromText("%PDF", "dos.pdf"));
        cut.FindAll(".sub-campos input")[0].Input("02/01/2024");
        ConfirmarMismoDocumento(cut);
    }

    // Con varios archivos no se envía sin confirmar que son un mismo documento, y cambiar la lista retira la confirmación.
    private static void ConfirmarMismoDocumento(IRenderedComponent<SubirDocumento> cut) => cut.Find("#sub-mismo-documento").Change(true);

    private IRenderedComponent<SubirDocumento> Abrir()
    {
        var cut = Render<SubirDocumento>(p => p.Add(x => x.Requerimiento, Requerimiento(Guid.NewGuid())).Add(x => x.Visible, true));
        Rellenar(cut);
        return cut;
    }

    private static IElement Boton(IRenderedComponent<SubirDocumento> cut, string texto) =>
        cut.FindAll("[role=dialog] button").First(b => b.TextContent.Trim() == texto && !b.HasAttribute("disabled"));

    private static void Subir(IRenderedComponent<SubirDocumento> cut) => Boton(cut, "Subir documento").Click();

    private static void DebeAvisar(IRenderedComponent<SubirDocumento> cut) =>
        cut.WaitForAssertion(() => cut.Find("[role=dialog] [role=alert]").TextContent.Should().Contain(Aviso));

    [Fact]
    public void Repetir_el_envio_tras_ver_el_aviso_lo_confirma()
    {
        var cut = Abrir();

        Subir(cut);
        DebeAvisar(cut);
        Subir(cut);

        _subida.Confirmaciones.Should().Equal(null, Confirmacion);
    }

    [Theory]
    [InlineData("quitar")]
    [InlineData("ordenar")]
    [InlineData("añadir")]
    public void Cambiar_los_archivos_olvida_el_aviso(string cambio)
    {
        var cut = Abrir();
        Subir(cut);
        DebeAvisar(cut);

        switch (cambio)
        {
            case "quitar":
                Boton(cut, "Quitar").Click();
                break;
            case "ordenar":
                Boton(cut, "Mover después").Click();
                break;
            default:
                cut.FindComponent<InputFile>().UploadFiles(InputFileContent.CreateFromText("%PDF", "tres.pdf"));
                break;
        }

        // Al quitar queda un solo archivo y ya no hay nada que confirmar.
        if (cambio != "quitar")
            ConfirmarMismoDocumento(cut);
        Subir(cut);

        _subida.Confirmaciones.Should().Equal(null, null);
    }

    [Fact]
    public void Otro_resultado_entre_medias_olvida_el_aviso()
    {
        _subida.Respuestas.Enqueue(Task.FromResult(Avisa));
        _subida.Respuestas.Enqueue(Task.FromResult(new RespuestaSubidaTec(ResultadoSubidaTec.Error, Mensaje: "Servidor ocupado.")));
        _subida.Respuestas.Enqueue(Task.FromException<RespuestaSubidaTec>(new InvalidOperationException()));
        var cut = Abrir();

        Subir(cut);
        DebeAvisar(cut);
        Subir(cut);
        Subir(cut);
        Subir(cut);

        _subida.Confirmaciones.Should().Equal(null, Confirmacion, null, null);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Un_aviso_que_llega_con_el_formulario_cerrado_no_confirma_nada_al_repetir(bool otroRequerimiento)
    {
        var enCurso = new TaskCompletionSource<RespuestaSubidaTec>();
        _subida.Respuestas.Enqueue(enCurso.Task);
        var cut = Abrir();
        Subir(cut);

        await cut.InvokeAsync(() => cut.FindComponent<DrawerFormulario>().Instance.VisibleChanged.InvokeAsync(false));
        cut.Render(p => p.Add(x => x.Visible, false));
        cut.Render(p =>
        {
            if (otroRequerimiento)
                p.Add(x => x.Requerimiento, Requerimiento(Guid.NewGuid()));
            p.Add(x => x.Visible, true);
        });
        await cut.InvokeAsync(() => enCurso.SetResult(Avisa));
        cut.WaitForAssertion(() => cut.FindAll("[role=dialog] input[type=file]").Should().Contain(i => !i.HasAttribute("disabled")));
        cut.FindAll(".sub-archivos li").Should().BeEmpty("el formulario se cerró y vuelve a empezar");
        Rellenar(cut);

        Subir(cut);

        _subida.Confirmaciones.Should().Equal(null, null);
        DebeAvisar(cut);
    }

    [Fact]
    public void Cambiar_de_requerimiento_con_el_aviso_a_la_vista_lo_olvida()
    {
        var cut = Abrir();
        Subir(cut);
        DebeAvisar(cut);

        cut.Render(p => p.Add(x => x.Requerimiento, Requerimiento(Guid.NewGuid())));
        Rellenar(cut);
        Subir(cut);

        _subida.Confirmaciones.Should().Equal(null, null);
    }
}
