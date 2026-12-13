using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Requisitos.Commands.AnadirRequisitoAPlantilla;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.Requisitos;

public class RecargaPlantillaRequisitosBajoRuntimeTests(DosTenantsTceFixture datos) : IClassFixture<DosTenantsTceFixture>
{
    [Fact]
    public async Task Tras_una_retirada_en_otro_circuito_se_puede_volver_a_pedir_el_tipo_solo_con_la_version_vigente()
    {
        var centro = await datos.CrearCentroAsync(datos.X, "B10380186", "Planta norte");
        await using var primero = datos.Runtime(datos.X);
        var tipo = new TipoDocumento("Formación del puesto", null, false, 0, AmbitoAplicacion.Trabajador);
        primero.TiposDocumento.Add(tipo);
        await primero.SaveChangesAsync();
        var atributos = new AtributosRequisito(OrigenRequisito.PropioTenant, ModoVigenciaRequisito.LaPoneElDocumento,
            null, null, true, "Vigente", DestinatarioRequisito.Todos, TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec);
        var inicial = PlantillaRequisitos.ParaCentro(centro);
        var requisito = inicial.AnadirRequisito(tipo, null, atributos);
        primero.PlantillasRequisitos.Add(inicial);
        await primero.SaveChangesAsync();
        var anterior = inicial.Version;

        await using var segundo = datos.Runtime(datos.X);
        var editada = await segundo.PlantillasRequisitos.Include(p => p.Requisitos).SingleAsync(p => p.Id == inicial.Id);
        editada.RetirarRequisito(requisito.Id);
        await segundo.SaveChangesAsync();
        var vigente = await primero.PlantillasRequisitos.AsNoTracking().Where(p => p.Id == inicial.Id)
            .Select(p => p.Version).SingleAsync();
        vigente.Should().NotBe(anterior);

        var handler = new AnadirRequisitoAPlantillaCommandHandler(new PlantillaRequisitosRepository(primero),
            new TipoDocumentoRepository(primero), primero, new AlcanceDatosServiceFalso(), primero,
            new AutorizacionInbound(datos.Administrador(datos.X)));
        var alta = new AnadirRequisitoAPlantillaCommand(inicial.Id, tipo.Id, null, atributos, vigente);
        // Mutaciones: reutilizar la versión rastreada o recargar solo la raíz y ver aún el requisito activo.
        var obsoleta = await handler.Handle(alta with { Version = anterior }, default);
        obsoleta.EsExitoso.Should().BeFalse();
        obsoleta.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        var resultado = await handler.Handle(alta, default);
        resultado.EsExitoso.Should().BeTrue();

        var requisitos = await segundo.RequisitosPlantilla.AsNoTracking().Where(r => r.PlantillaId == inicial.Id).ToListAsync();
        requisitos.Should().HaveCount(2);
        requisitos.Single(r => r.Id == requisito.Id).Activo.Should().BeFalse();
        requisitos.Single(r => r.Id == resultado.Valor).Activo.Should().BeTrue();
    }
}
