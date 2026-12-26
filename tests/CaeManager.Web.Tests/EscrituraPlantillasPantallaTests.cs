using Bunit;
using CaeManager.Application.Centros.Queries.ObtenerCentrosParaSelector;
using CaeManager.Application.Inbound.CatalogoBase.Queries;
using CaeManager.Application.Inbound.InformacionCentro;
using CaeManager.Application.Inbound.Requisitos.Commands.CrearPlantillaRequisitos;
using CaeManager.Application.Inbound.Requisitos.Commands.RetirarPlantillaRequisitos;
using CaeManager.Application.Inbound.Requisitos.Queries;
using CaeManager.Application.TiposDocumento.Queries.ObtenerTiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Inbound.Plantillas.Pages;
using CaeManager.Web.Features.Inbound.Plantillas.Servicios;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

public sealed class EscrituraPlantillasPantallaTests : BunitContext
{
    [Fact]
    public async Task Crear_y_retirar_envian_la_plantilla_correcta_una_sola_vez()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        this.ConRolDeEscritura();
        var centro = Guid.NewGuid();
        var clienteEmpresarial = Guid.NewGuid();
        var anterior = new PlantillaRequisitosResumenDto(Guid.NewGuid(), TipoPlantillaRequisitos.DeCentro,
            Guid.NewGuid(), true, 0, Guid.NewGuid());
        var nueva = new PlantillaRequisitosResumenDto(Guid.NewGuid(), TipoPlantillaRequisitos.DeCentro,
            centro, true, 0, Guid.NewGuid());
        var versionDetalle = Guid.NewGuid();
        var plantillas = new List<PlantillaRequisitosResumenDto> { anterior };

        var mediador = new MediadorPorFuncion(peticion =>
        {
            switch (peticion)
            {
                case ObtenerPlantillasRequisitosQuery:
                    return new PaginaPlantillasRequisitos(plantillas.ToList(), plantillas.Count, 1, 100, new(true, null, null));
                case ObtenerCatalogoBaseQuery:
                    return new CatalogoBaseDto([], []);
                case ObtenerCentrosParaGestionInboundQuery:
                    return new[]
                    {
                        new CentroSelectorDto(anterior.ReferenciaId, "Almacén", "Delta", "Delta", clienteEmpresarial),
                        new CentroSelectorDto(centro, "Planta Norte", "Delta", "Delta", clienteEmpresarial),
                    };
                case ObtenerTiposDocumentoQuery:
                    return Array.Empty<TipoDocumentoListaDto>();
                case ObtenerPlantillaRequisitosPorIdQuery consulta:
                    var fila = plantillas.Single(p => p.Id == consulta.Id);
                    return new PlantillaRequisitosDto(fila.Id, fila.Tipo, fila.ReferenciaId, true,
                        fila.Id == nueva.Id ? versionDetalle : fila.Version, [], PuedeEditar: true);
                case CrearPlantillaRequisitosCommand:
                    plantillas.Add(nueva);
                    return Result.Exito(nueva.Id);
                case RetirarPlantillaRequisitosCommand retirada:
                    plantillas.RemoveAll(p => p.Id == retirada.Id);
                    return Result.Exito();
                default:
                    throw new NotSupportedException(peticion.GetType().Name);
            }
        });
        Services.AddScoped<IMediator>(_ => mediador);
        Services.AddScoped<ToastService>();
        Services.AddScoped<ResolutorPlantillasRequisitos>();
        Services.AddScoped<IUsoDePlantillasRequisitos, UsoDePlantillasRequisitosNoDisponible>();

        var cut = Render<PlantillasRequisitos>();
        Task PulsarAsync(string texto, string selector = "[role=dialog] button") =>
            cut.FindAll(selector).Single(b => b.TextContent.Trim() == texto).ClickAsync(new MouseEventArgs());

        await PulsarAsync("Añadir", "button");
        await cut.FindAll("input[name=alta-nivel]").Single(r => r.ParentElement!.TextContent.Trim() == "Centro").ChangeAsync(true);
        await cut.Find("[role=dialog] select").ChangeAsync(centro.ToString());
        mediador.Enviadas.OfType<CrearPlantillaRequisitosCommand>().Should().BeEmpty();
        await PulsarAsync("Añadir");

        cut.Find("[role=dialog] h2").TextContent.Should().Contain("Planta Norte");
        await PulsarAsync("Retirar", ".pl-cab-acciones button");
        await PulsarAsync("Cancelar", ".modal-contenido button");
        cut.FindAll(".modal-contenido").Should().BeEmpty();
        mediador.Enviadas.OfType<RetirarPlantillaRequisitosCommand>().Should().BeEmpty();

        await PulsarAsync("Retirar", ".pl-cab-acciones button");
        mediador.Enviadas.OfType<RetirarPlantillaRequisitosCommand>().Should().BeEmpty();
        await PulsarAsync("Retirar", ".modal-contenido button");

        mediador.Enviadas.Where(p => p is ObtenerPlantillasRequisitosQuery
                or CrearPlantillaRequisitosCommand or RetirarPlantillaRequisitosCommand)
            .Should().SatisfyRespectively(
                p => p.Should().BeOfType<ObtenerPlantillasRequisitosQuery>(),
                p => p.Should().Be(new CrearPlantillaRequisitosCommand(TipoPlantillaRequisitos.DeCentro, centro)),
                p => p.Should().BeOfType<ObtenerPlantillasRequisitosQuery>(),
                p => p.Should().Be(new RetirarPlantillaRequisitosCommand(nueva.Id, versionDetalle)),
                p => p.Should().BeOfType<ObtenerPlantillasRequisitosQuery>());
        cut.FindAll("[role=dialog]").Should().BeEmpty();
        cut.FindAll("tr[data-plantilla]").Should().ContainSingle().Which
            .GetAttribute("data-plantilla").Should().Be(anterior.Id.ToString());
        cut.Find(".pl-fila-t").TextContent.Should().Contain("Almacén");
    }
}
