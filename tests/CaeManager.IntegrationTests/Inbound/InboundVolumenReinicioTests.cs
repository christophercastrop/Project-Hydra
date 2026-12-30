using CaeManager.Application.Common;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Seed;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound;

// Base propia para reproducir la versión anterior sin alterar la de las medidas de rendimiento.
public sealed class InboundVolumenReinicioTests(InboundVolumenFixture fixture) : IClassFixture<InboundVolumenFixture>
{
    [Fact]
    public async Task Completa_la_base_anterior_una_vez_y_respeta_la_retirada_manual_al_reiniciar()
    {
        using var ambito = fixture.Arnes.Servicios.CreateScope();
        var tce = fixture.Siembra.TenantTceId;
        using (AmbitoTenantExplicito.Establecer(tce))
        {
            await using var anterior = ambito.ServiceProvider.GetRequiredService<FabricaContextoDeBootstrap>().Crear();
            (await anterior.HistorialVigenciaContratos.AnyAsync()).Should().BeTrue();
            (await anterior.EvidenciasInbound.AnyAsync()).Should().BeTrue();
            var propia = await anterior.Empresas.SingleAsync(e => e.EsPropia);
            propia.RazonSocial.Should().Be("Logística Volumen Norte S.A.");
            propia.Cif.Should().Be(DatosPruebaSeeder.GenerarCifValido(8_400_100));
            (await anterior.Empresas.Where(e => e.Id == propia.Id).ExecuteDeleteAsync()).Should().Be(1);
            (await anterior.Empresas.Where(e => e.EsCritico != null)
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.RazonSocial, "Logística Volumen Norte S.A."))).Should().Be(1);
            var acta = await anterior.Documentos.SingleAsync();
            (await anterior.ExcepcionesRequisito.Where(e => e.TenantId == tce).ExecuteDeleteAsync()).Should().Be(2);
            (await anterior.EquivalenciasDocumentales.Where(e => e.TenantId == tce).ExecuteDeleteAsync()).Should().Be(2);
            (await anterior.Documentos.Where(d => d.Id == acta.Id).ExecuteDeleteAsync()).Should().Be(1);
            await fixture.Almacen.EliminarAsync(acta.ArchivoUrl!);
        }

        await fixture.SembrarAsync();

        var db = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var hoy = DiaDeNegocio.Hoy();
        Guid excepcionId;
        Guid equivalenciaId;
        Guid actaId;
        using (AmbitoTenantExplicito.Establecer(tce))
        {
            var reparada = await db.Empresas.SingleAsync(e => e.EsPropia);
            reparada.RazonSocial.Should().Be("Logística Volumen Norte, S.A.");
            reparada.Cif.Should().Be(DatosPruebaSeeder.GenerarCifValido(8_400_100));
            var centros = await db.Centros.Select(c => new { c.ClienteId, c.ViaAlta }).ToListAsync();
            centros.Should().HaveCount(PerfilVolumenInbound.Centros)
                .And.OnlyContain(c => c.ClienteId != reparada.Id && c.ViaAlta == ViaAltaCentro.Outbound);
            var acta = await db.Documentos.SingleAsync();
            actaId = acta.Id;
            fixture.Almacen.Archivos.Should().ContainKey(acta.ArchivoUrl!);
            var excepciones = await db.ExcepcionesRequisito.ToListAsync();
            excepciones.Should().HaveCount(2).And.OnlyContain(e => e.DocumentoRespaldoId == acta.Id && e.VigenteHasta == null);
            var equivalencias = await db.EquivalenciasDocumentales.ToListAsync();
            equivalencias.Should().HaveCount(2).And.OnlyContain(e => e.Activa);

            var excepcion = excepciones[0];
            excepcionId = excepcion.Id;
            excepcion.Editar(excepcion.Motivo, excepcion.AutorizadoPorNombre, excepcion.AutorizadoPorCargo,
                acta.Id, excepcion.VigenteDesde, vigenteHasta: hoy, hoy: hoy);
            equivalenciaId = equivalencias[0].Id;
            equivalencias[0].Retirar();
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
        }

        var archivos = fixture.Almacen.Archivos.Keys.ToArray();
        await fixture.SembrarAsync();

        using (AmbitoTenantExplicito.Establecer(tce))
        {
            var excepciones = await db.ExcepcionesRequisito.ToListAsync();
            excepciones.Should().HaveCount(2);
            excepciones.Single(e => e.Id == excepcionId).VigenteHasta.Should().Be(hoy);
            var equivalencias = await db.EquivalenciasDocumentales.ToListAsync();
            equivalencias.Should().HaveCount(2);
            equivalencias.Single(e => e.Id == equivalenciaId).Activa.Should().BeFalse();
            (await db.Documentos.SingleAsync()).Id.Should().Be(actaId);
            fixture.Almacen.Archivos.Keys.Should().BeEquivalentTo(archivos);
        }
    }
}

// Los índices únicos por Tenant impiden persistir dos tipos homónimos o dos plantillas activas del mismo Centro.
public sealed class InboundVolumenAmbiguedadTests
{
    private static TipoDocumento Tipo(string nombre) =>
        new(nombre, 12, true, 0, AmbitoAplicacion.Trabajador, sensibilidad: SensibilidadDocumental.DatosPersonales);

    [Fact]
    public void Dos_tipos_con_el_mismo_nombre_dejan_solo_los_nombres_inequivocos()
    {
        var formacion = Tipo(PerfilVolumenInbound.TipoFormacion);
        var tipos = InboundVolumenSeeder.TiposConNombreUnico(
            [Tipo(PerfilVolumenInbound.TipoEpi), formacion, Tipo(PerfilVolumenInbound.TipoEpi)]);

        tipos.Should().NotContainKey(PerfilVolumenInbound.TipoEpi);
        tipos[formacion.Nombre].Should().BeSameAs(formacion);
    }

    [Fact]
    public void Dos_requisitos_activos_de_EPI_del_Centro_se_omiten_con_aviso_sin_lanzar()
    {
        var epi = Tipo(PerfilVolumenInbound.TipoEpi);
        var centroId = Guid.NewGuid();
        PlantillaRequisitos Capa()
        {
            var plantilla = PlantillaRequisitos.ParaCentro(centroId);
            plantilla.AnadirRequisito(epi, null, new AtributosRequisito(
                OrigenRequisito.PropioTenant, ModoVigenciaRequisito.SinVencimiento, null, null, true, null,
                DestinatarioRequisito.Todos, TiposContratacion.Todos, [], AmbitoDocumentoRequisito.EspecificoCentro));
            return plantilla;
        }

        var capa = Capa();
        var registro = new LoggerQueCaptura();
        InboundVolumenSeeder.BuscarEntregaEpi([capa], centroId, epi.Id, registro).Should().NotBeNull();
        registro.Avisos().Should().BeEmpty();

        InboundVolumenSeeder.BuscarEntregaEpi([capa, Capa()], centroId, epi.Id, registro).Should().BeNull();
        registro.Avisos().Should().ContainSingle().Which.Should().Contain("EPI");
    }
}
