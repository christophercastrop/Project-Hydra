using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Migraciones;

public sealed partial class TurnosInboundTests
{
    [Theory]
    [InlineData("Activo")]
    [InlineData("Suspendido")]
    public async Task ConservaDudaDePropiaActividad_detiene_el_relevo_sin_cambiar_la_respuesta_anterior(string estado)
    {
        await using var db = Contexto();
        await MigrarAsync(db, "IdentificaAltaDeContrato");
        db.Tenants.AddRange(_a.Propietario, _b.Propietario);
        await db.SaveChangesAsync();
        await CrearContratoAsync(_a, _b);
        var id = _a.Contrato.Id;
        (await db.Database.ExecuteSqlAsync($"""
            UPDATE public."ContratosAcceso" SET "Estado" = {estado}, "PropiaActividad" = 'NoLoSe' WHERE "Id" = {id}
            """)).Should().Be(1);

        var subir = () => MigrarAsync(db, "ConservaDudaDePropiaActividad");
        var error = (await subir.Should().ThrowAsync<PostgresException>()).Which;
        error.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
        if (estado == "Suspendido")
            error.MessageText.Should().Contain("contratos suspendidos con duda de propia actividad");
        else
            error.ConstraintName.Should().Be("CK_ContratosAcceso_ActivoSinDuda");
        (await db.Database.GetAppliedMigrationsAsync()).Last().Should().EndWith("_IdentificaAltaDeContrato");
        (await db.Database.SqlQuery<bool>($"""
            SELECT EXISTS (SELECT FROM public."ContratosAcceso"
                WHERE "Id" = {id} AND "Estado" = {estado} AND "PropiaActividad" = 'NoLoSe')
              AND NOT EXISTS (SELECT FROM pg_constraint WHERE conrelid='public."ContratosAcceso"'::regclass
                AND conname='CK_ContratosAcceso_ActivoSinDuda') AS "Value"
            """).SingleAsync()).Should().BeTrue();

        // Simulación de la respuesta explícita en la base anterior. La migración nunca la elige.
        await db.Database.ExecuteSqlAsync($"""
            UPDATE public."ContratosAcceso" SET "PropiaActividad" = 'No' WHERE "Id" = {id}
            """);
        await subir();
        (await db.Database.SqlQuery<bool>($"""
            SELECT "Estado" = {estado} AND "PropiaActividad" = 'No' AS "Value"
            FROM public."ContratosAcceso" WHERE "Id" = {id}
            """).SingleAsync()).Should().BeTrue();
    }

    [Fact]
    public async Task ConservaDudaDePropiaActividad_conserva_el_contrato_anterior_al_revertir()
    {
        await using var db = Contexto();
        await MigrarAsync(db, "IdentificaAltaDeContrato");
        var anterior = await CatalogoAsync(db);
        await MigrarAsync(db, "ConservaDudaDePropiaActividad");
        (await db.Database.SqlQuery<bool>($"""
            SELECT EXISTS (SELECT FROM pg_constraint WHERE conrelid='public."ContratosAcceso"'::regclass
              AND conname='CK_ContratosAcceso_ActivoSinDuda' AND convalidated)
              AND strpos(pg_get_functiondef('public.app_inbound_tec_decidir_contrato(uuid,boolean)'::regprocedure),
                  'PropiaActividadPendiente')>0 AS "Value"
            """).SingleAsync()).Should().BeTrue();
        await MigrarAsync(db, "IdentificaAltaDeContrato");
        (await CatalogoAsync(db)).Should().Be(anterior);
        (await db.Database.SqlQuery<bool>($"""
            SELECT NOT EXISTS (SELECT FROM pg_constraint WHERE conrelid='public."ContratosAcceso"'::regclass
              AND conname='CK_ContratosAcceso_ActivoSinDuda') AS "Value"
            """).SingleAsync()).Should().BeTrue();
    }
}
