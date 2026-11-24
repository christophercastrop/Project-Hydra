using AngleSharp.Dom;
using Bunit;
using CaeManager.Application.Clientes.Queries.ObtenerClientePorId;
using CaeManager.Application.Comunicaciones.Queries.ObtenerConversacionPorId;
using CaeManager.Application.Comunicaciones.Queries.ObtenerNotasInternasConversacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Features.Comunicaciones.Pages;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// Panel de contexto de la conversación abierta con las pestañas «Ahora» / «Más datos» del lienzo (L-32 a L-34, PR-C5).
/// Lo que tenía main sin pestañas (ficha del Cliente empresarial con su CIF, «Crítico» y Gestor CAE, nota fija del contacto, notas del
/// equipo, documentos citados con su enlace y notas del Cliente empresarial) se fija aquí en la pestaña que le toca, también con el rol
/// Consulta. Las dos hojas se pintan siempre y la inactiva va con <c>hidden</c>: dentro de «Ahora» viven componentes con borrador.
/// </summary>
public partial class ComunicacionesGen2Tests
{
    private static readonly Guid DocumentoCitadoId = Guid.Parse("5d1b0f3e-2c7a-4b8e-9a64-0c1f6d7e8a21");

    private async Task<(IRenderedComponent<Bandeja> Cut, Escenario Escenario)> AbrirConContextoCompletoAsync(
        string? notasDelCliente = "Pagan a 60 días.", string asunto = "Documentación pendiente", string? telefono = "+34 600 000 000")
    {
        var conversacion = Conversacion(asunto, ClienteRefrielectric);
        var escenario = new Escenario
        {
            NotaContacto = NotaDeCarmen(),
            Detalle = _ => DetalleDe(conversacion) with
            {
                TelefonoContacto = telefono,
                DocumentosCitados =
                [
                    new DocumentoCitadoDetalleDto(DocumentoCitadoId, "TC2", "Carmen Ruiz", null, NivelConfianzaDocumentoCitado.Confirmado)
                ]
            }
        };
        escenario.Conversaciones.Add(conversacion);
        escenario.NotasInternas.Add(new NotaInternaDetalleDto(Guid.NewGuid(), Guid.NewGuid(), "Pedir el TC2 antes del viernes.", DateTime.UtcNow));
        escenario.Interceptar = p => p is ObtenerClientePorIdQuery q
            ? Task.FromResult<object?>(new ClienteDetalleDto(
                q.Id, ClienteRefrielectric.RazonSocial, "A11111111", true, notasDelCliente, DateTime.UtcNow, null, Guid.NewGuid()))
            : null;
        var (cut, _) = Renderizar(escenario);
        await SeleccionarFila(cut, asunto);
        cut.WaitForAssertion(() => cut.FindAll(".bandeja-cliente [data-hoja]").Should().HaveCount(2));
        return (cut, escenario);
    }

    private static IElement HojaAhora(IRenderedComponent<Bandeja> cut) => cut.Find(".bandeja-cliente [data-hoja='ahora']");

    private static IElement HojaMasDatos(IRenderedComponent<Bandeja> cut) => cut.Find(".bandeja-cliente [data-hoja='mas-datos']");

    private static IElement PestanaDelContexto(IRenderedComponent<Bandeja> cut, string etiqueta) =>
        cut.FindAll(".bandeja-cliente [role='tab']").Single(t => t.TextContent.Trim() == etiqueta);

    [Fact]
    public async Task El_panel_de_contexto_ofrece_las_pestanas_Ahora_y_Mas_datos_y_abre_en_Ahora()
    {
        var (cut, _) = await AbrirConContextoCompletoAsync();

        cut.FindAll(".bandeja-cliente [role='tab']").Select(t => t.TextContent.Trim()).Should().Equal("Ahora", "Más datos");
        PestanaDelContexto(cut, "Ahora").GetAttribute("aria-selected").Should().Be("true", "la pestaña por defecto es «Ahora»");
        PestanaDelContexto(cut, "Más datos").GetAttribute("aria-selected").Should().Be("false");
        HojaAhora(cut).HasAttribute("hidden").Should().BeFalse();
        HojaMasDatos(cut).HasAttribute("hidden").Should().BeTrue("la hoja de «Más datos» no se ve hasta abrirla");
    }

    [Fact]
    public async Task Cada_elemento_del_contexto_que_ya_existia_sigue_en_su_pestana()
    {
        var (cut, _) = await AbrirConContextoCompletoAsync();
        var ahora = HojaAhora(cut);
        var masDatos = HojaMasDatos(cut);

        ahora.QuerySelector(".bandeja-cliente-titulo")!.TextContent.Should().Contain("Contexto del Cliente empresarial");
        ahora.QuerySelector(".bandeja-cliente-identidad h3")!.TextContent.Trim().Should().Be(ClienteRefrielectric.RazonSocial);
        ahora.QuerySelector(".bandeja-cliente-cif")!.TextContent.Trim().Should().Be("CIF A11111111");
        ahora.QuerySelector(".bandeja-cliente-cabecera")!.TextContent.Should().Contain("Crítico");
        var datos = ahora.QuerySelector(".bandeja-cliente-datos")!;
        datos.QuerySelectorAll("dt").Select(d => d.TextContent.Trim()).Should().Equal("Gestor CAE", "Teléfono");
        datos.QuerySelectorAll("dd").Select(d => d.TextContent.Trim()).Should().Equal("Sin asignar", "+34 600 000 000");
        ahora.QuerySelectorAll(".nota-fija").Should().ContainSingle("la nota fija del contacto es de «Ahora»");
        ahora.QuerySelectorAll(".notas-equipo").Should().ContainSingle("las notas del equipo son de «Ahora»");
        ahora.QuerySelector(".bandeja-documentos-citados")!.TextContent.Should().Contain("Documentos citados").And.Contain("TC2").And.Contain("Carmen Ruiz");
        ahora.QuerySelector("a.bandeja-documento-citado-nombre")!.GetAttribute("href").Should().Be($"/documentos?documentoId={DocumentoCitadoId}");

        masDatos.QuerySelector(".bandeja-cliente-notas")!.TextContent.Should().Contain("Notas del Cliente empresarial").And.Contain("Pagan a 60 días.");
        ahora.QuerySelectorAll(".bandeja-cliente-notas").Should().BeEmpty("las notas del Cliente empresarial no se repiten en «Ahora»");
        masDatos.QuerySelectorAll(".nota-fija, .notas-equipo, .bandeja-documentos-citados, .bandeja-cliente-identidad").Should().BeEmpty(
            "lo de «Ahora» no se duplica en «Más datos»");
    }

    [Fact]
    public async Task Abrir_Mas_datos_muestra_su_hoja_y_oculta_la_de_Ahora_sin_desmontarla_con_el_borrador_de_la_nota_fija()
    {
        var (cut, _) = await AbrirConContextoCompletoAsync();
        await Boton(cut, ".nota-fija button", "Editar").ClickAsync(new MouseEventArgs());
        await cut.Find(".nota-fija-area").InputAsync(new ChangeEventArgs { Value = "Llamar por la tarde." });

        await PestanaDelContexto(cut, "Más datos").ClickAsync(new MouseEventArgs());

        PestanaDelContexto(cut, "Más datos").GetAttribute("aria-selected").Should().Be("true");
        HojaMasDatos(cut).HasAttribute("hidden").Should().BeFalse();
        HojaAhora(cut).HasAttribute("hidden").Should().BeTrue();
        HojaAhora(cut).QuerySelector(".nota-fija-area")!.GetAttribute("value").Should().Be("Llamar por la tarde.",
            "cambiar de pestaña no destruye el borrador de la nota fija");

        await PestanaDelContexto(cut, "Ahora").ClickAsync(new MouseEventArgs());

        HojaAhora(cut).HasAttribute("hidden").Should().BeFalse();
        HojaAhora(cut).QuerySelector(".nota-fija-area")!.GetAttribute("value").Should().Be("Llamar por la tarde.");
    }

    [Fact]
    public async Task Al_abrir_otra_conversacion_el_panel_vuelve_a_la_pestana_Ahora()
    {
        var primera = Conversacion("Primera conversación", ClienteRefrielectric);
        var segunda = Conversacion("Segunda conversación", ClienteEbro);
        var escenario = new Escenario();
        escenario.Conversaciones.AddRange([primera, segunda]);
        escenario.Detalle = id => DetalleDe(escenario.Conversaciones.Single(c => c.Id == id));
        var (cut, _) = Renderizar(escenario);
        await SeleccionarFila(cut, "Primera conversación");
        await PestanaDelContexto(cut, "Más datos").ClickAsync(new MouseEventArgs());
        PestanaDelContexto(cut, "Más datos").GetAttribute("aria-selected").Should().Be("true", "control positivo: se pudo abrir «Más datos»");

        await SeleccionarFila(cut, "Segunda conversación");

        cut.WaitForAssertion(() => cut.Find(".bandeja-cliente-identidad").TextContent.Should().Contain(ClienteEbro.RazonSocial));
        PestanaDelContexto(cut, "Ahora").GetAttribute("aria-selected").Should().Be("true");
        HojaMasDatos(cut).HasAttribute("hidden").Should().BeTrue();
    }

    [Fact]
    public async Task Sin_notas_del_Cliente_la_pestana_Mas_datos_lo_dice_en_vez_de_quedar_en_blanco()
    {
        var (cut, _) = await AbrirConContextoCompletoAsync(notasDelCliente: null);

        HojaMasDatos(cut).QuerySelector(".bandeja-cliente-notas").Should().BeNull();
        HojaMasDatos(cut).TextContent.Should().Contain("Esta conversación no tiene más datos que mostrar.");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    public async Task Sin_telefono_de_contacto_la_ficha_no_pinta_la_fila_Telefono(string? telefono)
    {
        var (cut, _) = await AbrirConContextoCompletoAsync(telefono: telefono);

        HojaAhora(cut).QuerySelectorAll(".bandeja-cliente-datos dt").Select(d => d.TextContent.Trim()).Should().Equal("Gestor CAE");
    }

    [Fact]
    public async Task Con_notas_del_Cliente_la_pestana_Mas_datos_no_muestra_el_aviso_de_vacio()
    {
        var (cut, _) = await AbrirConContextoCompletoAsync();

        HojaMasDatos(cut).TextContent.Should().NotContain("no tiene más datos que mostrar");
    }

    [Fact]
    public async Task El_rol_Consulta_ve_las_mismas_pestanas_y_los_mismos_elementos_del_contexto()
    {
        this.ConRolDeEscritura(Roles.Consulta);

        var (cut, _) = await AbrirConContextoCompletoAsync();

        cut.FindAll(".composer").Should().BeEmpty("control positivo: es Consulta, no ve el editor");
        cut.FindAll(".bandeja-cliente [role='tab']").Select(t => t.TextContent.Trim()).Should().Equal("Ahora", "Más datos");
        var ahora = HojaAhora(cut);
        ahora.QuerySelector(".bandeja-cliente-identidad h3")!.TextContent.Trim().Should().Be(ClienteRefrielectric.RazonSocial);
        ahora.QuerySelectorAll(".notas-equipo").Should().ContainSingle();
        ahora.QuerySelector("a.bandeja-documento-citado-nombre")!.GetAttribute("href").Should().Be($"/documentos?documentoId={DocumentoCitadoId}");
        HojaMasDatos(cut).QuerySelector(".bandeja-cliente-notas")!.TextContent.Should().Contain("Pagan a 60 días.");
    }
}
