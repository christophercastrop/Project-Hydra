using Bunit;
using CaeManager.Application.Centros.Queries.ObtenerCentrosParaSelector;
using CaeManager.Application.Inbound.CatalogoBase.Queries;
using CaeManager.Application.Inbound.InformacionCentro;
using CaeManager.Application.Inbound.Requisitos.Commands.AnadirRequisitoAPlantilla;
using CaeManager.Application.Inbound.Requisitos.Queries;
using CaeManager.Application.TiposDocumento.Queries.ObtenerTiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Inbound.Plantillas.Pages;
using CaeManager.Web.Features.Inbound.Plantillas.Servicios;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CaeManager.Web.Tests;

public class AyudaPlantillasRequisitosTests : BunitContext
{
    [Theory]
    [InlineData("es-ES", "Añadir requisito", "Guardar", "Los documentos de un vehículo o máquina no impiden la entrada")]
    [InlineData("ca-ES", "Afegeix requisit", "Desa", "Els documents d'un vehicle o una màquina no impedeixen l'entrada")]
    public async Task La_ayuda_del_alta_y_del_listado_excluye_los_vehiculos_aunque_sean_obligatorios(
        string idioma, string anadir, string guardar, string excepcion)
    {
        using var cultura = new CulturaTemporal(idioma);
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        this.ConRolDeEscritura();
        Services.AddScoped<ToastService>();
        Services.AddScoped<ResolutorPlantillasRequisitos>();
        Services.AddScoped<IUsoDePlantillasRequisitos, UsoDePlantillasRequisitosNoDisponible>();
        var actividad = new ActividadCatalogoDto(Guid.NewGuid(), "montaje", "Montaje", []);
        var plantilla = new PlantillaRequisitosDto(Guid.NewGuid(), TipoPlantillaRequisitos.PorActividad,
            actividad.Id, true, Guid.NewGuid(), [], PuedeEditar: true);
        var vehiculo = Tipo("Revisión de la grúa", AmbitoAplicacion.Vehiculo);
        var trabajador = Tipo("Formación en altura", AmbitoAplicacion.Trabajador);
        var mediador = new MediadorPorFuncion(peticion => peticion switch
        {
            ObtenerCatalogoBaseQuery => new CatalogoBaseDto([actividad], []),
            ObtenerCentrosParaGestionInboundQuery => Array.Empty<CentroSelectorDto>(),
            ObtenerTiposDocumentoQuery => new[] { vehiculo, trabajador },
            ObtenerPlantillaRequisitosPorIdQuery => plantilla,
            AnadirRequisitoAPlantillaCommand comando => Anadir(comando),
            _ => throw new InvalidOperationException(peticion.GetType().Name),
        });
        Services.AddSingleton<IMediator>(mediador);
        var cut = Render<RequisitosPlantilla>(p => p.Add(c => c.Id, plantilla.Id));
        await cut.WaitForElement($"button[aria-label='{anadir}']").ClickAsync(new MouseEventArgs());
        cut.WaitForElement("button[role=option]");
        await cut.FindAll("button[role=option]").Single(b => b.TextContent.Contains(trabajador.Nombre)).ClickAsync(new MouseEventArgs());
        cut.FindAll("[data-pieza=se-exige-al-guardar]").Should().ContainSingle();
        cut.Find("#e-obligatorio").TextContent.Should().Contain(
            idioma == "es-ES" ? "Empresa o de Trabajador" : "Empresa o de Treballador");
        await cut.FindAll("button[role=option]").Single(b => b.TextContent.Contains(vehiculo.Nombre)).ClickAsync(new MouseEventArgs());
        cut.FindAll("[data-pieza=se-exige-al-guardar]").Should().BeEmpty();
        cut.Find("#e-obligatorio").TextContent.Should().Contain(excepcion);
        await cut.FindAll("button").Last(b => b.TextContent.Trim() == guardar).ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() => cut.Find(".rq-tabla").TextContent.Should().Contain(vehiculo.Nombre));
        cut.Find("[data-pieza=ayuda-vehiculo]").TextContent.Should().Contain(excepcion);
        mediador.Enviadas.OfType<AnadirRequisitoAPlantillaCommand>().Single().Atributos.BloqueaAcceso.Should().BeTrue();

        Result<Guid> Anadir(AnadirRequisitoAPlantillaCommand comando)
        {
            var a = comando.Atributos;
            var fila = new RequisitoPlantillaDto(Guid.NewGuid(), comando.TipoDocumentoId, null, EntidadRequisito.VehiculoOMaquina,
                a.Origen, a.ModoVigencia, a.VigenciaMeses, null, a.BloqueaAcceso, null, DestinatarioRequisito.Todos,
                TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec, true);
            plantilla = plantilla with { Requisitos = [fila] };
            return Result.Exito(fila.Id);
        }
    }

    private static TipoDocumentoListaDto Tipo(string nombre, AmbitoAplicacion ambito) =>
        new(Guid.NewGuid(), nombre, null, false, 0, ambito, RequisitoDocumental.No, NaturalezaJuridica.RequisitoCliente,
            null, null, null, null, false, false, false, default, []);
}
