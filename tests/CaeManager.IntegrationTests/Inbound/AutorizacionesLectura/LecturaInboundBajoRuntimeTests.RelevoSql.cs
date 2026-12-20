using CaeManager.Migrations.PostgreSQL.Migrations;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

public partial class LecturaInboundBajoRuntimeTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Relevo_sql_conserva_el_plan_preparado_por_el_lector_anterior(bool documentos)
    {
        await using var db = Contexto(_lector.Id);
        await using var tx = await db.Database.BeginTransactionAsync();
        Migration migracion = documentos ? new VinculoVersionValidadaInbound() : new VeredictosTecPorNivel();
        foreach (var operacion in migracion.DownOperations.Cast<SqlOperation>())
            await db.Database.ExecuteSqlRawAsync(operacion.Sql.Replace("{", "{{").Replace("}", "}}"));
        // LIMIT 0 comprueba el descriptor sin leer originales ni requerir un Actor de otra sesión.
        await db.Database.ExecuteSqlRawAsync(documentos
            ? "PREPARE anterior AS SELECT * FROM public.app_inbound_documentos_autorizados(NULL::uuid) LIMIT 0"
            : "PREPARE anterior AS SELECT * FROM public.app_inbound_tec_veredictos() LIMIT 0");
        await db.Database.ExecuteSqlRawAsync("EXECUTE anterior");
        foreach (var operacion in migracion.UpOperations.Cast<SqlOperation>())
            await db.Database.ExecuteSqlRawAsync(operacion.Sql.Replace("{", "{{").Replace("}", "}}"));
        await db.Database.ExecuteSqlRawAsync("EXECUTE anterior");
        await db.Database.ExecuteSqlRawAsync("DEALLOCATE anterior");
        await tx.RollbackAsync();
    }
}
