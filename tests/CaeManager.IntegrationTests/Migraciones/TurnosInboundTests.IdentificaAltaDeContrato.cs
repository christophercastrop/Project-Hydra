using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Migraciones;

public sealed partial class TurnosInboundTests
{
    [Fact]
    public async Task IdentificaAltaDeContrato_conserva_el_contrato_anterior_al_revertir()
    {
        await using var db = Contexto();
        await MigrarAsync(db, "ControlaGeneracionDeIdentidad");
        var anterior = await CatalogoAsync(db);
        await MigrarAsync(db, "IdentificaAltaDeContrato");
        (await db.Database.SqlQuery<bool>($"""
            SELECT (SELECT indisunique AND indnkeyatts=3 AND indpred IS NOT NULL FROM pg_index
              WHERE indexrelid='public."UX_ContratosAcceso_OperacionAlta"'::regclass)
              AND (SELECT relforcerowsecurity FROM pg_class WHERE oid='public."ContratosAcceso"'::regclass) AS "Value"
            """).SingleAsync()).Should().BeTrue();
        await MigrarAsync(db, "ControlaGeneracionDeIdentidad");
        (await CatalogoAsync(db)).Should().Be(anterior);
        (await db.Database.SqlQuery<bool>($"""
            SELECT to_regclass('public."UX_ContratosAcceso_OperacionAlta"') IS NULL AS "Value"
            """).SingleAsync()).Should().BeTrue();
    }
}
