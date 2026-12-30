using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Migraciones;

public sealed partial class TurnosInboundTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReservaResumenVencimientos_preserva_las_entregas_del_dia_al_bajar(bool confirmada)
    {
        await using var db = Contexto();
        await MigrarAsync(db, "ReservaResumenVencimientos");
        var id = Guid.NewGuid();
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO public."EntregasResumenVencimientos"
                ("Id", "TenantId", "DiaNegocio", "HuellaDestinatario", "Confirmada", "Reintentable")
            VALUES ({id}, gen_random_uuid(), (now() AT TIME ZONE 'Europe/Madrid')::date, repeat('a',64), {confirmada}, false)
            """);

        var bajar = () => MigrarAsync(db, "AnadeProcedenciaSugerida");
        var error = (await bajar.Should().ThrowAsync<PostgresException>()).Which;
        error.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
        error.MessageText.Should().Contain("reservas de resumen");
        (await db.Database.GetAppliedMigrationsAsync()).Last().Should().EndWith("_ReservaResumenVencimientos");
        (await db.Database.SqlQuery<bool>($"""
            SELECT "Confirmada" = {confirmada} AND NOT "Reintentable" AS "Value"
            FROM public."EntregasResumenVencimientos" WHERE "Id" = {id}
            """).SingleAsync()).Should().BeTrue();

        // El día anterior ya no interviene. Un rechazo acreditado del día de hoy se puede reintentar.
        await db.Database.ExecuteSqlAsync($"""
            UPDATE public."EntregasResumenVencimientos" SET "DiaNegocio" = "DiaNegocio" - 1 WHERE "Id" = {id};
            INSERT INTO public."EntregasResumenVencimientos"
                ("Id", "TenantId", "DiaNegocio", "HuellaDestinatario", "Confirmada", "Reintentable")
            VALUES (gen_random_uuid(), gen_random_uuid(), (now() AT TIME ZONE 'Europe/Madrid')::date, repeat('b',64), false, true)
            """);
        await bajar();
    }

    [Fact]
    public async Task ReservaResumenVencimientos_conserva_el_contrato_anterior_al_revertir()
    {
        await using var db = Contexto();
        await MigrarAsync(db, "AnadeProcedenciaSugerida");
        var anterior = await CatalogoAsync(db);
        await MigrarAsync(db, "ReservaResumenVencimientos");
        (await db.Database.SqlQuery<bool>($"""
            SELECT (SELECT relrowsecurity AND relforcerowsecurity
              AND has_column_privilege('cae_app_runtime',oid,'Reintentable','UPDATE')
              AND NOT has_column_privilege('cae_app_runtime',oid,'TenantId','UPDATE')
              AND NOT has_table_privilege('cae_app_runtime',oid,'DELETE')
              AND NOT has_table_privilege('cae_app_soporte',oid,'SELECT')
              AND EXISTS (SELECT FROM pg_policy WHERE polrelid=pg_class.oid AND polwithcheck IS NOT NULL AND polqual IS NOT NULL)
              AND EXISTS (SELECT FROM pg_index WHERE indrelid=pg_class.oid AND indisunique
                  AND indexrelid='public."UX_EntregasResumen_Tenant_Dia_Destinatario"'::regclass)
              FROM pg_class WHERE oid='public."EntregasResumenVencimientos"'::regclass) AS "Value"
            """).SingleAsync()).Should().BeTrue();
        await MigrarAsync(db, "AnadeProcedenciaSugerida");
        (await CatalogoAsync(db)).Should().Be(anterior);
        (await db.Database.SqlQuery<bool>($"""
            SELECT to_regclass('public."EntregasResumenVencimientos"') IS NULL AS "Value"
            """).SingleAsync()).Should().BeTrue();
    }
}
