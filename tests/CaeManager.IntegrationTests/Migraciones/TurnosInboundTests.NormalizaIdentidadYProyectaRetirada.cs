using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Migraciones;

public sealed partial class TurnosInboundTests
{
    [Fact]
    public async Task NormalizaIdentidadYProyectaRetirada_conserva_el_contrato_anterior_al_revertir()
    {
        await using var db = Contexto();
        await MigrarAsync(db, "LeeEquivalenciasPorNivel");
        var anterior = await CatalogoAsync(db);
        await MigrarAsync(db, "NormalizaIdentidadYProyectaRetirada");
        (await db.Database.SqlQuery<bool>($"""
            SELECT strpos(pg_get_function_result('public.app_inbound_tce_trabajadores_del_contrato(uuid,uuid)'::regprocedure),'Retirada') > 0
              AND has_function_privilege('cae_app_runtime','public.app_inbound_tce_trabajadores_del_contrato(uuid,uuid)','EXECUTE')
              AND NOT has_function_privilege('cae_app_soporte','public.app_inbound_tce_trabajadores_del_contrato(uuid,uuid)','EXECUTE') AS "Value"
            """).SingleAsync()).Should().BeTrue();
        await MigrarAsync(db, "LeeEquivalenciasPorNivel");
        (await CatalogoAsync(db)).Should().Be(anterior);
        (await db.Database.SqlQuery<bool>($"""
            SELECT strpos(pg_get_function_result('public.app_inbound_tce_trabajadores_del_contrato(uuid,uuid)'::regprocedure),'Retirada') = 0 AS "Value"
            """).SingleAsync()).Should().BeTrue();
    }
}
