using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Migraciones;

public sealed partial class TurnosInboundTests
{
    [Fact]
    public async Task AnadeProcedenciaSugerida_conserva_el_contrato_anterior_al_revertir()
    {
        await using var db = Contexto();
        await MigrarAsync(db, "AnadeDestinatarioDocumentoInbound");
        var anterior = await CatalogoAsync(db);
        await MigrarAsync(db, "AnadeProcedenciaSugerida");
        (await db.Database.SqlQuery<bool>($"""
            SELECT has_column_privilege('cae_app_runtime','public."RespuestasSugeridas"','HuellaFuentesMacro','INSERT')
              AND has_column_privilege('cae_app_runtime','public."RespuestasSugeridas"','HuellaFuentesMacro','SELECT')
              AND NOT has_column_privilege('cae_app_soporte','public."RespuestasSugeridas"','HuellaFuentesMacro','SELECT') AS "Value"
            """).SingleAsync()).Should().BeTrue();
        await MigrarAsync(db, "AnadeDestinatarioDocumentoInbound");
        (await CatalogoAsync(db)).Should().Be(anterior);
        (await db.Database.SqlQuery<bool>($"""
            SELECT NOT EXISTS (SELECT FROM pg_attribute WHERE attrelid='public."RespuestasSugeridas"'::regclass AND attname='HuellaFuentesMacro') AS "Value"
            """).SingleAsync()).Should().BeTrue();
    }
}
