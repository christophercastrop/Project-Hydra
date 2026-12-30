using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Migraciones;

public sealed partial class TurnosInboundTests
{
    [Fact]
    public async Task CotejaAsignacionPendiente_conserva_el_contrato_anterior_al_revertir()
    {
        await using var db = Contexto();
        await MigrarAsync(db, "NormalizaIdentidadYProyectaRetirada");
        var anterior = await CatalogoAsync(db);
        await MigrarAsync(db, "CotejaAsignacionPendiente");
        (await db.Database.SqlQuery<bool>($"""
            SELECT strpos(pg_get_function_result('public.app_inbound_tce_asignaciones_del_contrato_v2(uuid,uuid)'::regprocedure),'ReferenciaEmpleadora') > 0
              AND has_function_privilege('cae_app_runtime','public.app_inbound_tce_asignaciones_del_contrato_v2(uuid,uuid)','EXECUTE')
              AND NOT has_function_privilege('cae_app_soporte','public.app_inbound_tce_asignaciones_del_contrato_v2(uuid,uuid)','EXECUTE') AS "Value"
            """).SingleAsync()).Should().BeTrue();
        await MigrarAsync(db, "NormalizaIdentidadYProyectaRetirada");
        (await CatalogoAsync(db)).Should().Be(anterior);
        (await db.Database.SqlQuery<bool>($"""
            SELECT strpos(pg_get_function_result('public.app_inbound_tce_asignaciones_del_contrato_v2(uuid,uuid)'::regprocedure),'ReferenciaEmpleadora') = 0 AS "Value"
            """).SingleAsync()).Should().BeTrue();
    }
}
