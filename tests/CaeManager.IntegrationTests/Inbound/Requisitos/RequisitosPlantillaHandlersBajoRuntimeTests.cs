using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.Inbound.Requisitos.Commands.AnadirRequisitoAPlantilla;
using CaeManager.Application.Inbound.Requisitos.Commands.CrearRequisitoPropio;
using CaeManager.Application.Inbound.Requisitos.Commands.EditarRequisitoPlantilla;
using CaeManager.Application.Inbound.Requisitos.Commands.RetirarRequisitoPlantilla;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Tenants;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.Requisitos;

public class RequisitosPlantillaHandlersBajoRuntimeTests(DosTenantsTceFixture datos) : IClassFixture<DosTenantsTceFixture>
{
    private static readonly AtributosRequisito Basicos = new(
        OrigenRequisito.PropioTenant, ModoVigenciaRequisito.LaPoneElDocumento, null, null, true, "Vigente",
        DestinatarioRequisito.Todos, TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec);

    [Fact]
    public async Task Una_plantilla_ajena_no_admite_alta_edicion_ni_retirada_de_requisitos()
    {
        var propia = await SembrarAsync(datos.X);
        var ajena = await SembrarAsync(datos.Y);

        await using var contexto = datos.Runtime(datos.X);
        var plantillas = new PlantillaRequisitosRepository(contexto);
        var tipos = new TipoDocumentoRepository(contexto);
        var cartera = new AlcanceDatosServiceFalso();
        var autorizacion = new AutorizacionInbound(datos.Administrador(datos.X));
        var anadir = new AnadirRequisitoAPlantillaCommandHandler(plantillas, tipos, contexto, cartera, contexto, autorizacion);
        var crear = new CrearRequisitoPropioCommandHandler(plantillas, tipos, cartera, contexto, autorizacion);
        var editar = new EditarRequisitoPlantillaCommandHandler(plantillas, tipos, contexto, cartera, contexto, autorizacion, new(true));
        var retirar = new RetirarRequisitoPlantillaCommandHandler(plantillas, cartera, contexto, autorizacion);

        // Se conoce incluso la versión vigente de Y. El tipo para el alta existe y es utilizable en X.
        var alta = new AnadirRequisitoAPlantillaCommand(ajena.Id, propia.TipoDisponible, null, Basicos, ajena.Version);
        var nuevo = new CrearRequisitoPropioCommand(ajena.Id, "Permiso de trabajo", AmbitoAplicacion.Trabajador,
            null, null, Basicos, ajena.Version);
        var cambio = new EditarRequisitoPlantillaCommand(ajena.Id, ajena.Requisito,
            Basicos with { Criterio = "Firmado" }, ajena.Version);
        var baja = new RetirarRequisitoPlantillaCommand(ajena.Id, ajena.Requisito, ajena.Version);

        (await anadir.Handle(alta, default)).Error.Should().Be(PlantillaRequisitosErrores.NoEncontrada);
        (await crear.Handle(nuevo, default)).Error.Should().Be(PlantillaRequisitosErrores.NoEncontrada);
        (await editar.Handle(cambio, default)).Error.Should().Be(PlantillaRequisitosErrores.NoEncontrada);
        (await retirar.Handle(baja, default)).Error.Should().Be(PlantillaRequisitosErrores.NoEncontrada);
        contexto.ChangeTracker.HasChanges().Should().BeFalse();
        await ComprobarSinCambiosAsync(datos.X, propia);
        await ComprobarSinCambiosAsync(datos.Y, ajena);

        // Control positivo con los mismos handlers y la versión que deja cada escritura.
        var plantilla = await contexto.PlantillasRequisitos.SingleAsync();
        (await anadir.Handle(alta with { PlantillaId = propia.Id, Version = plantilla.Version }, default))
            .EsExitoso.Should().BeTrue();
        (await crear.Handle(nuevo with { PlantillaId = propia.Id, Version = plantilla.Version }, default))
            .EsExitoso.Should().BeTrue();
        (await editar.Handle(cambio with { PlantillaId = propia.Id, RequisitoId = propia.Requisito, Version = plantilla.Version }, default))
            .EsExitoso.Should().BeTrue();
        (await retirar.Handle(baja with { PlantillaId = propia.Id, RequisitoId = propia.Requisito, Version = plantilla.Version }, default))
            .EsExitoso.Should().BeTrue();
    }

    private sealed record Semilla(Guid Id, Guid Version, Guid Requisito, Guid TipoUsado, Guid TipoDisponible);

    private async Task<Semilla> SembrarAsync(Tenant tenant)
    {
        var centro = await datos.CrearCentroAsync(tenant, "B10380186", "Planta norte");
        await using var contexto = datos.Runtime(tenant);
        var usado = new TipoDocumento("Formación del puesto", null, false, 0, AmbitoAplicacion.Trabajador);
        var disponible = new TipoDocumento("Diploma", null, false, 0, AmbitoAplicacion.Trabajador);
        contexto.TiposDocumento.AddRange(usado, disponible);
        await contexto.SaveChangesAsync();
        var plantilla = PlantillaRequisitos.ParaCentro(centro);
        var requisito = plantilla.AnadirRequisito(usado, null, Basicos);
        contexto.PlantillasRequisitos.Add(plantilla);
        await contexto.SaveChangesAsync();
        return new(plantilla.Id, plantilla.Version, requisito.Id, usado.Id, disponible.Id);
    }

    private async Task ComprobarSinCambiosAsync(Tenant tenant, Semilla esperada)
    {
        await using var contexto = datos.Runtime(tenant);
        var plantilla = await contexto.PlantillasRequisitos.IgnoreQueryFilters().Include(p => p.Requisitos).SingleAsync();
        plantilla.Id.Should().Be(esperada.Id);
        plantilla.Version.Should().Be(esperada.Version);
        var requisito = plantilla.Requisitos.Should().ContainSingle().Which;
        requisito.Id.Should().Be(esperada.Requisito);
        requisito.Activo.Should().BeTrue();
        requisito.Criterio.Should().Be("Vigente");
        (await contexto.TiposDocumento.IgnoreQueryFilters().Select(t => t.Id).ToListAsync())
            .Should().BeEquivalentTo([esperada.TipoUsado, esperada.TipoDisponible]);
    }
}
