using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Migraciones;

public sealed partial class TurnosInboundTests
{
    [Fact]
    public async Task FijaRevisionDocumental_conserva_el_contrato_anterior_al_revertir()
    {
        await using var db = Contexto();
        await MigrarAsync(db, "CotejaAsignacionPendiente");
        var anterior = await CatalogoAsync(db);
        await MigrarAsync(db, "FijaRevisionDocumental");
        (await db.Database.SqlQuery<bool>($"""
            SELECT (SELECT count(*)=2 FROM pg_trigger WHERE tgfoid='public.conserva_revision_documental()'::regprocedure)
              AND NOT has_column_privilege('cae_app_soporte','public."EvidenciasInbound"','IdentidadConfirmada','SELECT')
              AND NOT has_column_privilege('cae_app_runtime','public."VeredictosInbound"','CriteriosIncumplidos','UPDATE')
              AND has_column_privilege('cae_app_runtime','public."EvidenciasInbound"','CriteriosIncumplidos','INSERT') AS "Value"
            """).SingleAsync()).Should().BeTrue();
        await MigrarAsync(db, "CotejaAsignacionPendiente");
        (await CatalogoAsync(db)).Should().Be(anterior);
        (await db.Database.SqlQuery<bool>($"""
            SELECT to_regprocedure('public.conserva_revision_documental()') IS NULL AS "Value"
            """).SingleAsync()).Should().BeTrue();
    }
}
