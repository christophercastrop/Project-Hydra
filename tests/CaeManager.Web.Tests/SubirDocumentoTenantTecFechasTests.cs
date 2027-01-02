using Bunit;
using CaeManager.Web.Features.Inbound.TenantTec.Components;
using CaeManager.Web.Features.Inbound.TenantTec.Servicios;
using FluentAssertions;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>«Subir documento» del Tenant TEC: las fechas de emisión y vencimiento van en el <c>CampoFecha</c> del kit.</summary>
public sealed class SubirDocumentoTenantTecFechasTests : BunitContext
{
    private const string Campos = ".sub-campos input";
    private const string FaltaEmision = "Indica la fecha de emisión del documento.";
    private const string FechaNoValida = "Hay una fecha que no es válida.";

    private readonly Doble _subida = new();

    public SubirDocumentoTenantTecFechasTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddLogging();
        Services.AddScoped<ISubidaDocumentoTenantTec>(_ => _subida);
    }

    private static RequerimientoTec Requerimiento(Guid id) => new(
        id, "Cliente Uno S.A.", "Formación en altura", "Contratista Uno S.L.", null, EntidadRequerimientoTec.Trabajador,
        "Ana Pérez", null, "Centro Uno", EstadoRequerimientoTec.PendienteDeSubir, VigenciaRequerimientoTec.SinVigencia, null, 0,
        null, null, null, AccionRequerimientoTec.Subir, AdmiteSubida: true, HayDocumento: false, EsAptitudMedica: false, [], [], []);

    [Theory]
    [InlineData(true, AccionRequerimientoTec.Subir)]
    [InlineData(false, AccionRequerimientoTec.Subir)]
    [InlineData(true, AccionRequerimientoTec.SubirOtro)]
    [InlineData(false, AccionRequerimientoTec.SubirOtro)]
    public void Antes_de_elegir_archivo_se_identifica_el_pedido_y_se_avisa_de_que_el_original_es_general(
        bool enPagina, AccionRequerimientoTec accion)
    {
        var pedido = Requerimiento(Guid.NewGuid()) with { Accion = accion };
        var cut = Render<SubirDocumento>(p => p.Add(x => x.Requerimiento, pedido)
            .Add(x => x.EnPagina, enPagina).Add(x => x.Visible, true));

        var aviso = cut.Find("[data-destino-general]").TextContent;
        aviso.Should().Contain(pedido.ClienteEmpresarial).And.Contain(pedido.Centro)
            .And.Contain("documento general").And.Contain("otros Clientes");
        cut.FindAll(".sub-archivo [data-destino-general] ~ div input[type=file]").Should().NotBeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Antes_de_subir_se_identifica_al_destinatario_exclusivo(bool soloCentro)
    {
        var pedido = Requerimiento(Guid.NewGuid()) with
        {
            DestinoPropuesto = new CaeManager.Domain.Documentos.DestinatarioDocumento(Guid.NewGuid(), soloCentro ? Guid.NewGuid() : null),
            NombreDestinatario = "Organización Norte",
        };
        var cut = Render<SubirDocumento>(p => p.Add(x => x.Requerimiento, pedido).Add(x => x.Visible, true));
        cut.FindAll("[data-destino-general]").Should().BeEmpty();
        var aviso = cut.Find("[data-destino-especifico]").TextContent;
        aviso.Should().Contain("Organización Norte");
        aviso.Contains(pedido.Centro, StringComparison.Ordinal).Should().Be(soloCentro);
    }

    private IRenderedComponent<SubirDocumento> Abrir()
    {
        var cut = Render<SubirDocumento>(p => p.Add(x => x.Requerimiento, Requerimiento(Guid.NewGuid())).Add(x => x.Visible, true));
        cut.FindComponent<InputFile>().UploadFiles(InputFileContent.CreateFromText("%PDF", "uno.pdf"));
        return cut;
    }

    private static void Escribir(IRenderedComponent<SubirDocumento> cut, int campo, string texto) => cut.FindAll(Campos)[campo].Input(texto);

    private static AngleSharp.Dom.IElement Subir(IRenderedComponent<SubirDocumento> cut) =>
        cut.FindAll("[role=dialog] button").Single(b => b.TextContent.Trim() == "Subir documento");

    [Fact]
    public void Las_dos_fechas_son_CampoFecha_con_una_sola_etiqueta_enlazada_a_su_campo()
    {
        var cut = Abrir();

        cut.FindAll("[role=dialog] input[type=date]").Should().BeEmpty();
        var campos = cut.FindAll(Campos);
        campos.Should().HaveCount(2).And.OnlyContain(c => c.HasAttribute("data-campo-fecha"));
        var etiquetas = cut.FindAll(".sub-campos label");
        etiquetas.Select(e => e.TextContent).Should().Equal("Fecha de emisión", "Fecha de vencimiento");
        etiquetas.Select(e => e.GetAttribute("for")).Should().Equal(campos.Select(c => c.GetAttribute("id")));
    }

    [Fact]
    public void Las_fechas_escritas_viajan_en_la_solicitud()
    {
        using var reloj = RelojDePrueba.FijarDia();
        var cut = Abrir();
        Escribir(cut, 0, "02/01/2024");
        Escribir(cut, 1, "02/01/2099");

        cut.Find("[role=dialog]").TextContent.Should().Contain("Vencimiento: 02/01/2099.");
        Subir(cut).Click();

        _subida.Recibida!.Emision.Should().Be(new DateOnly(2024, 1, 2));
        _subida.Recibida.Vencimiento.Should().Be(new DateOnly(2099, 1, 2));
    }

    [Theory]
    [InlineData("15/03")]
    [InlineData("31/02/2026")]
    [InlineData("mañana")]
    [InlineData("")]
    public void Una_emision_que_deja_de_ser_una_fecha_queda_vacia_y_no_deja_subir_con_la_anterior(string texto)
    {
        var cut = Abrir();
        Escribir(cut, 0, "02/01/2024");
        Subir(cut).HasAttribute("disabled").Should().BeFalse("control: con la fecha entera se puede subir");

        Escribir(cut, 0, texto);

        Subir(cut).HasAttribute("disabled").Should().BeTrue();
        Subir(cut).GetAttribute("title").Should().Be(FaltaEmision);
        Subir(cut).Click();
        _subida.Recibida.Should().BeNull();
    }

    [Fact]
    public void Un_vencimiento_a_medias_no_se_envia_como_sin_vencimiento()
    {
        using var reloj = RelojDePrueba.FijarDia();
        var cut = Abrir();
        Escribir(cut, 0, "02/01/2024");
        Escribir(cut, 1, "02/01/2099");

        Escribir(cut, 1, "15/03");

        Subir(cut).HasAttribute("disabled").Should().BeTrue();
        Subir(cut).GetAttribute("title").Should().StartWith(FechaNoValida);
        cut.Find(".sub-comprobaciones").TextContent.Should().Contain(FechaNoValida).And.NotContain("Vencimiento: ");
        Subir(cut).Click();
        _subida.Recibida.Should().BeNull();

        Escribir(cut, 1, "");

        cut.Find(".sub-comprobaciones").TextContent.Should().NotContain(FechaNoValida);
        Subir(cut).Click();
        _subida.Recibida!.Vencimiento.Should().BeNull("vaciado a propósito es «sin vencimiento»");
    }

    [Fact]
    public void Un_vencimiento_anterior_a_la_emision_se_avisa_junto_a_su_campo_con_las_dos_fechas()
    {
        using var reloj = RelojDePrueba.FijarDia();
        const string Aviso = "La fecha de vencimiento (01/01/2024) es anterior a la de emisión (02/01/2024). Corrige las fechas.";
        var cut = Abrir();
        Escribir(cut, 0, "02/01/2024");
        Escribir(cut, 1, "01/01/2024");

        cut.FindAll(".sub-campos .campo-mensaje-error").Should().ContainSingle().Which.TextContent.Should().Be(Aviso);
        cut.FindAll(Campos)[1].GetAttribute("aria-invalid").Should().Be("true");
        cut.FindAll(Campos)[0].HasAttribute("aria-invalid").Should().BeFalse();
        Subir(cut).HasAttribute("disabled").Should().BeTrue();
        Subir(cut).GetAttribute("title").Should().Be(Aviso);
        cut.Find(".sub-comprobaciones").TextContent.Should().NotContain("ya está caducado");

        Escribir(cut, 1, "02/01/2099");

        cut.FindAll(".sub-campos .campo-mensaje-error").Should().BeEmpty();
        Subir(cut).HasAttribute("disabled").Should().BeFalse("corregida la fecha se puede subir");
    }

    [Fact]
    public void Un_vencimiento_igual_a_la_emision_pero_ya_pasado_no_se_avisa_como_anterior_a_ella()
    {
        var cut = Abrir();
        Escribir(cut, 0, "02/01/2024");
        Escribir(cut, 1, "02/01/2024");

        cut.FindAll(".sub-campos .campo-mensaje-error").Should().BeEmpty();
        cut.Find(".sub-comprobaciones").TextContent.Should().Contain("el documento ya está caducado");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void La_marca_de_una_fecha_a_medias_no_pasa_al_formulario_siguiente(bool otroRequerimiento)
    {
        var id = Guid.NewGuid();
        var cut = Render<SubirDocumento>(p => p.Add(x => x.Requerimiento, Requerimiento(id)).Add(x => x.Visible, true));
        Escribir(cut, 0, "15/03");
        Escribir(cut, 1, "15/03");

        if (otroRequerimiento)
        {
            cut.Render(p => p.Add(x => x.Requerimiento, Requerimiento(Guid.NewGuid())));
        }
        else
        {
            cut.Find(".drawer-cerrar").Click();
            cut.Render(p => p.Add(x => x.Visible, false));
            cut.Render(p => p.Add(x => x.Visible, true));
        }

        cut.FindAll(Campos).Should().OnlyContain(c => string.IsNullOrEmpty(c.GetAttribute("value")));
        cut.FindAll(".sub-campos .campo-mensaje-error").Should().BeEmpty();
        cut.Find(".sub-comprobaciones").TextContent.Should().NotContain(FechaNoValida);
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
