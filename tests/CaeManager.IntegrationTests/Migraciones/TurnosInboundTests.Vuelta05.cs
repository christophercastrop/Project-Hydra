using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Migraciones;

public sealed partial class TurnosInboundTests
{
    [Fact]
    public async Task Vuelta05_El_lector_anterior_cuenta_la_misma_asignacion_nueva_que_el_servidor_sin_abrir_la_puerta()
    {
        await using var db = Contexto();
        await PrepararAsync(db, Correccion);
        await using var a = Contexto(_a, runtime: true);
        await using var b = Contexto(_b, runtime: true);
        await ExigirRuntimeAsync(a);
        await ExigirRuntimeAsync(b);
        var antes = await PlazasAsync();
        antes.Should().Equal(_b.Trabajador);

        await MigrarAsync(db, Participacion);
        var anterior = await b.AsignacionesTrabajadorContratoAcceso.SingleAsync();
        anterior.Retirar(_b.Usuario, DateTime.UtcNow);
        await b.SaveChangesAsync();
        (await PlazasAsync()).Should().BeEmpty();

        var nueva = AsignacionTrabajadorContratoAcceso.Asignar(
            _a.Id, _a.Contrato.Id, _a.Contrato.CentroId, _b.Trabajador, _b.Usuario, DateTime.UtcNow);
        b.AsignacionesTrabajadorContratoAcceso.Add(nueva);
        await b.SaveChangesAsync();
        (await a.Database.SqlQuery<string>($"""
            SELECT public.app_inbound_tce_decidir_asignacion({_a.Contrato.Id}, {nueva.Id}, true, false) AS "Value"
            """).SingleAsync()).Should().Be("Confirmada");
        (await AsignacionesAsync(a, _b)).Should().Equal(_b.Trabajador);

        var ficha = await b.Trabajadores.SingleAsync(t => t.Id == _b.Trabajador);
        ficha.ActualizarFicha(null, null, null, null, null, DiaDeNegocio.Hoy().AddDays(2), null, null, null, null, null);
        await b.SaveChangesAsync();
        var servidor = await a.Database.SqlQuery<Guid>($"""
            SELECT "TrabajadorId" AS "Value"
              FROM public.app_inbound_tce_asignaciones_confirmadas_para_cupo({_b.Id}, NULL, NULL)
            """).ToListAsync();
        servidor.Should().Equal(antes);
        (await PlazasAsync()).Should().Equal(servidor);
        (await AsignacionesAsync(a, _b)).Should().BeEmpty();

        // Contexto nuevo, misma base con 05 y 06. El lector de 04A se conserva sin cambios.
        async Task<Guid[]> PlazasAsync()
        {
            await using var lector = Contexto(_a, runtime: true);
            IContratosAccesoQueryContext contratos = lector;
            var filas = await contratos.ListarAsignacionesConfirmadasAsync(_b.Id, null, null,
                CancellationToken.None, conEmpresaDeBaja: true);
            return filas.Where(f => f.ContratoAccesoId == _a.Contrato.Id && f.CentroId == _a.Contrato.CentroId)
                .Select(f => f.TrabajadorId).ToArray();
        }
    }
}
