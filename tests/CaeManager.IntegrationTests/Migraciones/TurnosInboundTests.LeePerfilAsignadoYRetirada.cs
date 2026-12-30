using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.PerfilesTrabajador;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Migraciones;

public sealed partial class TurnosInboundTests
{
    [Fact]
    public async Task LeePerfilAsignadoYRetirada_impide_reactivar_una_correccion_al_bajar()
    {
        await using var db = Contexto();
        await PrepararAsync(db, "LeePerfilAsignadoYRetirada");
        var puesto = PuestoCatalogo.Nuevo("montaje-prueba", "Montaje");
        db.CatalogoPuestos.Add(puesto);
        await db.SaveChangesAsync();
        var hoy = DiaDeNegocio.Hoy();
        await using var app = Contexto(_a, runtime: true);
        var inicial = CorreccionPerfilTrabajador.Corregir(_a.Contrato.Id, _b.Id, _b.Trabajador, puesto, [], [], hoy);
        app.CorreccionesPerfilTrabajador.Add(inicial);
        await app.SaveChangesAsync();
        var retirada = inicial.Retirar(hoy);
        app.CorreccionesPerfilTrabajador.Add(retirada);
        await app.SaveChangesAsync();

        var bajar = () => MigrarAsync(db, "ConservaIdiomaYContenidoReclamacion");
        var error = (await bajar.Should().ThrowAsync<PostgresException>()).Which;
        error.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
        error.MessageText.Should().Contain("No se pueden perder retiradas");
        (await db.Database.GetAppliedMigrationsAsync()).Last().Should().EndWith("_LeePerfilAsignadoYRetirada");
        (await app.CorreccionesPerfilTrabajador.AsNoTracking().AnyAsync(c => c.Id == retirada.Id && c.Retirada))
            .Should().BeTrue();
    }

    [Fact]
    public async Task LeePerfilAsignadoYRetirada_conserva_el_contrato_anterior_al_revertir()
    {
        await using var db = Contexto();
        await MigrarAsync(db, "ConservaIdiomaYContenidoReclamacion");
        var anterior = await CatalogoAsync(db);
        await MigrarAsync(db, "LeePerfilAsignadoYRetirada");
        (await db.Database.SqlQuery<bool>($"""
            SELECT strpos(pg_get_function_result('public.app_inbound_tec_requerimientos_perfil()'::regprocedure),
                'AsignacionPerfilId') > 0
              AND has_function_privilege('cae_app_runtime','public.app_inbound_perfil_asignado(uuid,uuid)','EXECUTE')
              AND NOT has_function_privilege('cae_app_soporte','public.app_inbound_perfil_asignado(uuid,uuid)','EXECUTE')
              AND NOT has_function_privilege('cae_app_aprovisionamiento','public.app_inbound_perfil_asignado(uuid,uuid)','EXECUTE') AS "Value"
            """).SingleAsync()).Should().BeTrue();
        await MigrarAsync(db, "ConservaIdiomaYContenidoReclamacion");
        (await CatalogoAsync(db)).Should().Be(anterior);
        (await db.Database.SqlQuery<bool>($"""
            SELECT to_regprocedure('public.app_inbound_perfil_asignado(uuid,uuid)') IS NULL AS "Value"
            """).SingleAsync()).Should().BeTrue();
    }
}
