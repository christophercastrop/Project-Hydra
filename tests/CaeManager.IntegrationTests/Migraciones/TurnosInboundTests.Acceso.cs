using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerActividadContratosAcceso;
using CaeManager.Domain.Common;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.IntegrationTests.Inbound;
using FluentAssertions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CaeManager.IntegrationTests.Migraciones;

public sealed partial class TurnosInboundTests
{
    private const string Participacion = "LimitaAccesoALaParticipacionDeLaEmpleadora";

    [Fact]
    public async Task G4_03_La_puerta_respeta_el_periodo_y_solo_informa_de_la_Participacion_propia()
    {
        await using var db = Contexto();
        await PrepararAsync(db, Correccion);
        // B trabaja en el Centro de A, pero su alta en la Empresa todavía no ha llegado.
        var altaFutura = DiaDeNegocio.Hoy().AddDays(1);
        (await db.Database.ExecuteSqlAsync($"""
            UPDATE public."Trabajadores" SET "FechaAltaEmpresa" = {altaFutura}
             WHERE "TenantId" = {_b.Id} AND "Id" = {_b.Trabajador}
            """)).Should().Be(1);
        var anterior = await CatalogoAsync(db);
        await using var a = Contexto(_a, runtime: true);
        await using var b = Contexto(_b, runtime: true);

        // La puerta usa now() de A y la consulta de actividad exige una instantánea estable.
        async Task ComprobarPuertaAsync(bool comprobarParticipacion)
        {
            while (true)
            {
                await using var lectura = await a.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead);
                var instante = await a.Database.SqlQuery<DateTime>($"""SELECT pg_catalog.now() AS "Value" """).SingleAsync();
                var manana = DiaDeNegocio.De(instante).AddDays(1);
                if (manana != altaFutura)
                {
                    // Si cambió el día en Madrid, exigir el valor anterior y renovar la instantánea
                    // de A para que vea la corrección confirmada por la otra conexión.
                    (await db.Database.ExecuteSqlAsync($"""
                        UPDATE public."Trabajadores" SET "FechaAltaEmpresa" = {manana}
                         WHERE "TenantId" = {_b.Id} AND "Id" = {_b.Trabajador} AND "FechaAltaEmpresa" = {altaFutura}
                        """)).Should().Be(1);
                    altaFutura = manana;
                    continue;
                }

                await ComprobarPlazasAsync(a, plazasConMain: 0);
                (await AsignacionesAsync(a, _b)).Should().BeEmpty();
                if (comprobarParticipacion)
                {
                    (await AfectadosAsync(a, _b)).Should().BeEmpty("el mismo contrato no pertenece al Tenant propietario A");
                    (await AfectadosAsync(a, _a)).Should().BeEmpty("el alta de B es futura");
                }
                return;
            }
        }

        (await AsignacionesAsync(a, _b)).Should().Equal(_b.Trabajador);
        (await AsignacionesAsync(b, _a)).Should().Equal(_a.Trabajador);

        await ComprobarPlazasAsync(a, plazasConMain: 1);
        await MigrarAsync(db, "LimitaAccesoAlPeriodoEnLaEmpresa");
        await ComprobarPuertaAsync(comprobarParticipacion: false);
        (await AsignacionesAsync(b, _a)).Should().Equal(_a.Trabajador);
        await MigrarAsync(db, Participacion);
        await AislamientoAsync();
        await ComprobarPuertaAsync(comprobarParticipacion: true);
        (await AfectadosAsync(b, _b)).Should().Equal(_a.Trabajador);
        (await a.Database.SqlQuery<Guid>($"""
            SELECT "TrabajadorId" AS "Value"
              FROM public.app_inbound_tce_asignaciones_confirmadas_para_cupo({_b.Id}, NULL, NULL)
            """).ToListAsync()).Should().Equal(new[] { _b.Trabajador }, "la asignación sigue confirmada y ocupa plaza");
        (await b.Database.SqlQuery<Guid>($"""
            SELECT "TrabajadorId" AS "Value"
              FROM public.app_inbound_tce_asignaciones_confirmadas_para_cupo({_b.Id}, NULL, NULL)
            """).ToListAsync()).Should().BeEmpty("el contexto firmado de B no puede consultar el cupo de A");

        await VolverAsync(db, Correccion, anterior);
        (await AsignacionesAsync(a, _b)).Should().Equal(_b.Trabajador);
        (await AsignacionesAsync(b, _a)).Should().Equal(_a.Trabajador);
        (await b.Database.SqlQuery<DateOnly>($"""SELECT "FechaAltaEmpresa" AS "Value" FROM public."Trabajadores" """)
            .SingleAsync()).Should().Be(altaFutura);
    }

    private async Task ComprobarPlazasAsync(CaeManagerDbContext app, int plazasConMain)
    {
        // La llamada de main (94f8f8703) no tenía el argumento conEmpresaDeBaja.
        // Reproducimos su lectura y agrupación sobre la misma base que usa la consulta de actividad.
        IContratosAccesoQueryContext contratos = app;
        var filas = await contratos.ListarAsignacionesConfirmadasAsync(_b.Id, null, null, CancellationToken.None);
        var porContrato = filas.CountBy(a => (a.ContratoAccesoId, a.CentroId)).ToDictionary();
        porContrato.GetValueOrDefault((_a.Contrato.Id, _a.Contrato.CentroId)).Should().Be(plazasConMain);

        var tenant = new TenantActualAmbiental { TenantId = _a.Id };
        var servicios = new ServiceCollection();
        servicios.AddLogging();
        servicios.AddMediatR(c => c.RegisterServicesFromAssemblyContaining<LineaInboundVigenteQuery>());
        servicios.AddSingleton<IRequestHandler<LineaInboundVigenteQuery, bool>>(
            new LineaInboundVigenteQueryHandler(app, tenant, TimeProvider.System));
        await using var proveedor = servicios.BuildServiceProvider();
        var consulta = new ObtenerActividadContratosAccesoQueryHandler(contratos, new AlcanceDatosServiceFalso(),
            new AutorizacionInboundQuePermite(), tenant, proveedor.GetRequiredService<ISender>());
        var actividad = await consulta.Handle(new ObtenerActividadContratosAccesoQuery([_a.Contrato.Id]), CancellationToken.None);
        actividad.Should().Contain(_a.Contrato.Id, 1, "el alta futura impide el acceso pero conserva la plaza confirmada");
    }

    private static Task<List<Guid>> AsignacionesAsync(CaeManagerDbContext app, Lado origen) =>
        app.Database.SqlQuery<Guid>($"""
            SELECT "TrabajadorId" AS "Value" FROM public.app_inbound_tce_asignaciones_confirmadas({origen.Id}, NULL, NULL)
            """).ToListAsync();

    private static Task<List<Guid>> AfectadosAsync(CaeManagerDbContext app, Lado destino) =>
        app.Database.SqlQuery<Guid>($"""
            SELECT "TrabajadorId" AS "Value" FROM public.app_inbound_tce_acceso_por_participacion(
                {destino.Contrato.Id}, {destino.Contrato.Participaciones.Single().Id})
            """).ToListAsync();
}
