using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.CoordinacionPreventiva;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.FormulariosCentro;

public partial class PublicacionFormularioCentroBajoRuntimeTests
{
    [Fact]
    public async Task La_zona_no_se_retira_con_trabajos_pendientes_y_la_franja_no_sobrevive_a_un_cambio_de_vigencia()
    {
        var centro = _requisitos.CentroId!.Value;
        var dia = DiaDeNegocio.Hoy().AddDays(3);
        var desde = DiaDeNegocio.InicioEnUtc(dia);
        var hasta = DiaDeNegocio.InicioEnUtc(dia.AddDays(1));
        var ahora = DateTime.UtcNow;
        ContratoAcceso contrato;
        ActividadContrato actividad;
        await using (var semilla = Contexto(_tce.Id))
        {
            var empresa = new Empresa("Montajes", "B10380194");
            var clienteEmpresarial = await semilla.Empresas.SingleAsync();
            semilla.Empresas.Add(empresa);
            var catalogo = new ActividadCatalogo("revision", "Revisión");
            semilla.CatalogoActividades.Add(catalogo);
            contrato = ContratoAcceso.Crear(clienteEmpresarial.Id, centro, empresa.Id, dia, dia, null);
            semilla.ContratosAcceso.Add(contrato);
            actividad = ActividadContrato.Anadir(contrato.Id, catalogo, _usuario);
            semilla.Add(actividad);
            await semilla.SaveChangesAsync();
        }

        await using var db = Contexto(_tce.Id, _usuario);
        var zona = new ZonaTrabajoCentro(centro, "Muelle", _usuario, ahora);
        db.Add(zona);
        await db.SaveChangesAsync();
        var trabajo = new TrabajoProgramadoCentro(contrato, contrato.Participaciones.Single(), actividad,
            zona, desde, hasta, _usuario, ahora);
        db.Add(trabajo);
        await db.SaveChangesAsync();
        await using var ajeno = Contexto(_otro.Id, _ajeno);
        (await ajeno.Set<ZonaTrabajoCentro>().IgnoreQueryFilters().AnyAsync()).Should().BeFalse();
        (await ajeno.Set<TrabajoProgramadoCentro>().IgnoreQueryFilters().AnyAsync()).Should().BeFalse();

        async Task Rechaza(string codigo)
        {
            var error = await FluentActions.Awaiting(() => db.SaveChangesAsync()).Should().ThrowAsync<DbUpdateException>();
            error.Which.InnerException.Should().BeOfType<PostgresException>().Which.SqlState.Should().Be(codigo);
            db.ChangeTracker.Clear();
        }
        zona.Retirar(_usuario, DateTime.UtcNow);
        await Rechaza("23514");
        db.Add(new ZonaTrabajoCentro(centro, "muelle", _usuario, ahora));
        await Rechaza("23505");
        db.Add(new ZonaTrabajoCentro(centro, "Cubierta", _ajeno, ahora));
        await Rechaza("42501");

        var pendiente = await db.Set<TrabajoProgramadoCentro>().AsTracking().SingleAsync();
        db.Entry(pendiente).Property(p => p.HastaUtc).CurrentValue = hasta.AddMicroseconds(1);
        await Rechaza("23514");
        pendiente = await db.Set<TrabajoProgramadoCentro>().AsTracking().SingleAsync();
        pendiente.Cancelar(_usuario, DateTime.UtcNow);
        await db.SaveChangesAsync();
        var actual = await db.Set<ZonaTrabajoCentro>().AsTracking().SingleAsync();
        actual.Retirar(_usuario, DateTime.UtcNow);
        await db.SaveChangesAsync();
        (await db.Set<ZonaTrabajoCentro>().AsNoTracking().SingleAsync()).RetiradaEnUtc.Should().NotBeNull();
        (await db.RegistrosAuditoria.CountAsync(r => r.EntidadId == zona.Id || r.EntidadId == trabajo.Id)).Should().Be(4);
    }
}
