using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Requisitos.Commands.AnadirRequisitoAPlantilla;
using CaeManager.Application.Inbound.Requisitos.Commands.CrearPlantillaRequisitos;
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
    public async Task La_copia_persiste_con_identidad_propia_y_solo_en_el_Tenant_TCE_de_origen()
    {
        var origen = await datos.CrearCentroAsync(datos.X, "B10380194", "Planta de origen");
        var destino = await datos.CrearCentroAsync(datos.X, "B10380228", "Planta de destino");
        var plantilla = PlantillaRequisitos.ParaCentro(origen);
        var tipo = new TipoDocumento("Formación para la copia", null, false, 0, AmbitoAplicacion.Trabajador);
        var liquidacion = new TipoDocumento("Liquidación mensual", null, false, 0, AmbitoAplicacion.Empresa);
        liquidacion.EstablecerPerfilDocumentoOficial(PerfilDocumentoOficial.Rlc);
        plantilla.AnadirRequisito(liquidacion, null, new AtributosRequisito(OrigenRequisito.PropioTenant,
            ModoVigenciaRequisito.Fija, 3, null, true, null, DestinatarioRequisito.Todos,
            TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec)
        {
            PeriodoLiquidacionSombra = new(PerfilDocumentoOficial.Rlc, 1)
        });
        var inicial = plantilla.AnadirRequisito(tipo, null, new AtributosRequisito(OrigenRequisito.PropioTenant,
            ModoVigenciaRequisito.LaPoneElDocumento, null, null, true, "Revisar", DestinatarioRequisito.Todos,
            TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec));
        await using (var alta = datos.Runtime(datos.X))
        {
            alta.TiposDocumento.AddRange(tipo, liquidacion);
            alta.PlantillasRequisitos.Add(plantilla);
            await alta.SaveChangesAsync();
        }

        await using var contexto = datos.Runtime(datos.X);
        var handler = new CrearPlantillaRequisitosCommandHandler(new PlantillaRequisitosRepository(contexto),
            contexto, contexto, contexto, new AlcanceDatosServiceFalso(), contexto,
            new AutorizacionInbound(datos.Administrador(datos.X)), new TipoDocumentoRepository(contexto));
        var resultado = await handler.Handle(new CrearPlantillaRequisitosCommand(TipoPlantillaRequisitos.DeCentro, destino)
        {
            CopiarRequisitosDe = new(plantilla.Id, plantilla.Version)
        }, default);
        resultado.EsExitoso.Should().BeTrue();

        await using var lectura = datos.Runtime(datos.X);
        var copiados = await lectura.RequisitosPlantilla.Where(r => r.PlantillaId == resultado.Valor).ToListAsync();
        copiados.Should().HaveCount(2);
        copiados.Single(r => r.TipoDocumentoId == liquidacion.Id).MesesAtrasLiquidacionSombra.Should().Be(1);
        copiados.Single(r => r.TipoDocumentoId == liquidacion.Id).PerfilLiquidacionSombra.Should().Be(PerfilDocumentoOficial.Rlc);
        var copia = copiados.Single(r => r.TipoDocumentoId == tipo.Id);
        copia.MesesAtrasLiquidacionSombra.Should().BeNull();
        copia.Id.Should().NotBe(inicial.Id);
        copia.TipoDocumentoId.Should().Be(tipo.Id);
        copia.Criterio.Should().Be("Revisar");
        await using var ajeno = datos.Runtime(datos.Y);
        (await ajeno.RequisitosPlantilla.AnyAsync(r => r.Id == copia.Id)).Should().BeFalse();
    }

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
