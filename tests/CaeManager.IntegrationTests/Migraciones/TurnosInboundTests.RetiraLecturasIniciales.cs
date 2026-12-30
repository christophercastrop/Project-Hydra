using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Migraciones;

public sealed partial class TurnosInboundTests
{
    [Fact]
    public async Task RetiraLecturasIniciales_conserva_el_contrato_anterior_al_revertir()
    {
        await using var db = Contexto();
        await MigrarAsync(db, "ConservaDudaDePropiaActividad");
        var anterior = await CatalogoAsync(db);
        await MigrarAsync(db, "RetiraLecturasIniciales");
        (await db.Database.SqlQuery<bool>($"""
            SELECT NOT has_function_privilege('cae_app_runtime','public.app_inbound_documentos_autorizados(uuid)','EXECUTE')
              AND NOT has_function_privilege('cae_app_runtime','public.app_inbound_tec_veredictos()','EXECUTE')
              AND has_function_privilege('cae_app_runtime','public.app_inbound_tec_veredictos_v4()','EXECUTE')
              AND has_function_privilege('cae_app_runtime','public.app_inbound_documentos_autorizados_v3(uuid)','EXECUTE') AS "Value"
            """).SingleAsync()).Should().BeTrue();
        await MigrarAsync(db, "ConservaDudaDePropiaActividad");
        (await CatalogoAsync(db)).Should().Be(anterior);
        (await db.Database.SqlQuery<bool>($"""
            SELECT has_function_privilege('cae_app_runtime','public.app_inbound_documentos_autorizados(uuid)','EXECUTE')
              AND has_function_privilege('cae_app_runtime','public.app_inbound_tec_veredictos()','EXECUTE') AS "Value"
            """).SingleAsync()).Should().BeTrue();
    }
}
