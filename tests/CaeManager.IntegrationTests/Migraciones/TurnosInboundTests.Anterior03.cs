using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Migraciones;

public sealed partial class TurnosInboundTests
{
    [Fact]
    public async Task G4_03_La_version_anterior_retira_reasigna_confirma_y_retira_la_Participacion()
    {
        await using var db = Contexto();
        await PrepararAsync(db, Correccion);
        await MigrarAsync(db, Participacion);
        await using var a = Contexto(_a, runtime: true);
        await using var b = Contexto(_b, runtime: true);
        await ExigirRuntimeAsync(a);
        await ExigirRuntimeAsync(b);

        // El mapeo de ambas entidades se conserva. EF envía el mismo INSERT y los mismos UPDATE.
        var anterior = await b.AsignacionesTrabajadorContratoAcceso.SingleAsync();
        anterior.Retirar(_b.Usuario, DateTime.UtcNow);
        await b.SaveChangesAsync();
        (await AsignacionesAsync(a, _b)).Should().BeEmpty();

        var nueva = AsignacionTrabajadorContratoAcceso.Asignar(
            _a.Id, _a.Contrato.Id, _a.Contrato.CentroId, _b.Trabajador, _b.Usuario, DateTime.UtcNow);
        b.AsignacionesTrabajadorContratoAcceso.Add(nueva);
        await b.SaveChangesAsync();
        (await a.Database.SqlQuery<string>($"""
            SELECT public.app_inbound_tce_decidir_asignacion({_a.Contrato.Id}, {nueva.Id}, true, false) AS "Value"
            """).ToListAsync()).Should().Equal("Confirmada");
        (await AsignacionesAsync(a, _b)).Should().Equal(_b.Trabajador);
        (await a.Database.SqlQuery<Guid>($"""
            SELECT "TrabajadorId" AS "Value"
              FROM public.app_inbound_tce_coteja_identidad({_b.Id}, {_a.Contrato.CentroId}, {_b.Trabajador}, NULL)
            """).ToListAsync()).Should().Equal(_b.Trabajador);

        var relevo = Empresa.CrearComoContraparte("Empresa de relevo", "B10380210");
        a.Empresas.Add(relevo);
        await a.SaveChangesAsync();
        var contrato = await a.ContratosAcceso.Include(c => c.Participaciones).SingleAsync();
        var sale = contrato.Participaciones.Single().Id;
        var hoy = DiaDeNegocio.Hoy();
        contrato.AnadirParticipacion(relevo.Id, hoy.AddDays(-1));
        contrato.RetirarParticipacionPorId(sale, hoy, _a.Usuario, DateTime.UtcNow);
        await a.SaveChangesAsync();
        (await AsignacionesAsync(a, _b)).Should().BeEmpty();
        (await AsignacionesAsync(b, _a)).Should().Equal(_a.Trabajador);
        (await b.Database.SqlQuery<int>($"""
            SELECT count(*)::int AS "Value" FROM public.app_inbound_tec_credenciales()
            """).SingleAsync()).Should().Be(0);
    }
}
