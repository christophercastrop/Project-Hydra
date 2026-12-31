using Bunit;
using CaeManager.Application.Retencion.Queries;
using CaeManager.Application.Configuracion;
using CaeManager.Application.Configuracion.Commands.FijarPlazoRetencionDocumentos;
using CaeManager.Application.TiposDocumento.Commands.FijarPlazoRetencionTipoDocumento;
using CaeManager.Domain.Common;
using CaeManager.Web.Features.Configuracion.Pages;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CaeManager.Web.Tests;

public class PlazosConservacionTests : BunitContext
{
    private PlazosConservacionDto? _datos;
    private readonly List<object> _ordenes = [];
    private readonly Guid _tenant = Guid.NewGuid();
    private readonly Guid _tipo = Guid.NewGuid();

    public PlazosConservacionTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddScoped<IMediator>(_ => new MediadorPorFuncion(Responder));
        _datos = new(_tenant, 4, [new(_tipo, "Seguro", 2)]);
    }

    private static Task Pulsar(IRenderedComponent<PlazosConservacion> cut, string texto) =>
        cut.FindAll("button").Single(b => b.TextContent.Trim() == texto).ClickAsync(new MouseEventArgs());

    [Fact]
    public async Task El_general_solo_se_guarda_tras_revisarlo_y_confirmarlo()
    {
        var cut = Render<PlazosConservacion>(p => p.Add(c => c.TenantId, _tenant));
        await Pulsar(cut, "Consultar plazos");
        cut.FindAll("select")[1].QuerySelectorAll("option").Should().HaveCount(5);
        cut.FindAll("select")[1].Change("1");
        await Pulsar(cut, "Revisar cambio");
        cut.Find("[role=dialog]").TextContent.Should().Contain("4 años").And.Contain("1 año");
        _ordenes.Should().BeEmpty();
        await Pulsar(cut, "Guardar plazo");
        _ordenes.Should().Equal(new FijarPlazoRetencionDocumentosCommand(1, 4, _tenant));
        cut.Find("[role=status]").TextContent.Should().Contain("guardado");
    }

    [Theory]
    [InlineData("", null)]
    [InlineData("5", 5)]
    public async Task Puede_volver_a_heredar_o_fijar_un_plazo_propio(string opcion, int? esperado)
    {
        var cut = Render<PlazosConservacion>(p => p.Add(c => c.TenantId, _tenant));
        await Pulsar(cut, "Consultar plazos");
        cut.FindAll("select")[0].Change(_tipo.ToString());
        cut.FindAll("select")[1].TextContent.Should().Contain("Heredar el plazo general (4 años)");
        cut.FindAll("select")[1].Change(opcion);
        await Pulsar(cut, "Revisar cambio");
        cut.Find("[role=dialog]").TextContent.Should().Contain("Seguro");
        await Pulsar(cut, "Guardar plazo");
        _ordenes.Should().Equal(new FijarPlazoRetencionTipoDocumentoCommand(_tipo, esperado, 2, 4, _tenant));
        cut.Find("[role=status]").TextContent.Should().Contain("guardado");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Una_lectura_denegada_o_un_cambio_de_organizacion_descarta_la_confirmacion(bool denegar)
    {
        var cut = Render<PlazosConservacion>(p => p.Add(c => c.TenantId, _tenant));
        await Pulsar(cut, "Consultar plazos");
        cut.FindAll("select")[1].Change("1");
        await Pulsar(cut, "Revisar cambio");
        _datos = denegar ? null : new(Guid.NewGuid(), 4, []);
        await Pulsar(cut, "Guardar plazo");
        _ordenes.Should().BeEmpty();
        cut.FindAll("select").Should().BeEmpty();
        cut.Find("[role=alert]").TextContent.Should().Contain("confirmar");
    }

    [Fact]
    public async Task Si_cambia_el_general_mientras_se_confirma_la_herencia_hay_que_revisar_de_nuevo()
    {
        var cut = Render<PlazosConservacion>(p => p.Add(c => c.TenantId, _tenant));
        await Pulsar(cut, "Consultar plazos");
        cut.FindAll("select")[0].Change(_tipo.ToString());
        cut.FindAll("select")[1].Change("");
        await Pulsar(cut, "Revisar cambio");
        _datos = _datos! with { AniosGenerales = 1 };
        await Pulsar(cut, "Guardar plazo");
        _ordenes.Should().BeEmpty();
        cut.FindAll("select").Should().BeEmpty();
        cut.Find("[role=alert]").TextContent.Should().Contain("confirmar");
    }

    private object? Responder(object request)
    {
        if (request is ObtenerSolicitudesPurgaQuery { SoloPlazos: true }) return new ResumenRetencionDto([], _datos);
        _ordenes.Add(request);
        var anterior = _datos!;
        _datos = request switch
        {
            FijarPlazoRetencionDocumentosCommand general => anterior with { AniosGenerales = general.Anios },
            FijarPlazoRetencionTipoDocumentoCommand tipo => anterior with
            {
                Tipos = [anterior.Tipos.Single(t => t.Id == tipo.TipoDocumentoId) with { AniosPropios = tipo.Anios }]
            },
            _ => throw new NotSupportedException()
        };
        return Result.Exito();
    }
}
