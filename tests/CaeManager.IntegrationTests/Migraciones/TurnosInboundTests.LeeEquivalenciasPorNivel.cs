using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Migraciones;

public sealed partial class TurnosInboundTests
{
    [Fact]
    public async Task LeeEquivalenciasPorNivel_conserva_el_contrato_anterior_al_revertir()
    {
        await using var db = Contexto();
        await MigrarAsync(db, "LeePerfilAsignadoYRetirada");
        var anterior = await CatalogoAsync(db);
        await MigrarAsync(db, "LeeEquivalenciasPorNivel");
        (await db.Database.SqlQuery<bool>($"""
            SELECT has_function_privilege('cae_app_runtime','public.app_inbound_tec_veredictos_v4()','EXECUTE')
              AND NOT has_function_privilege('cae_app_soporte','public.app_inbound_tec_veredictos_v4()','EXECUTE')
              AND NOT has_function_privilege('cae_app_aprovisionamiento','public.app_inbound_tec_veredictos_v4()','EXECUTE') AS "Value"
            """).SingleAsync()).Should().BeTrue();
        await MigrarAsync(db, "LeePerfilAsignadoYRetirada");
        (await CatalogoAsync(db)).Should().Be(anterior);
        (await db.Database.SqlQuery<bool>($"""
            SELECT to_regprocedure('public.app_inbound_tec_veredictos_v4()') IS NULL AS "Value"
            """).SingleAsync()).Should().BeTrue();
    }
}
