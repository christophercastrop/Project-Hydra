using System;
using System.Linq;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using static CaeManager.Migrations.PostgreSQL.Migrations.LecturaInboundPorParticipacion;

namespace CaeManager.Migrations.PostgreSQL.Migrations;

[DbContext(typeof(CaeManagerDbContext))]
[Migration("20261218053100_CadenaVersionesValidadasInbound")]
public sealed class CadenaVersionesValidadasInbound : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(PropietarioFuncionesInbound.Comprobar);
        // Misma lectura X-1, permisos y traza que v2. La edición necesita una fila del original
        // (sin vínculo) y otra por cada evidencia del Tenant TCE que acredita la misma cadena.
        var sql = new VinculoVersionValidadaInbound().UpOperations.OfType<SqlOperation>().Single().Sql
            .Replace("app_inbound_documentos_autorizados_v2", "app_inbound_documentos_autorizados_v3", StringComparison.Ordinal);
        sql = UnaSolaVez(sql, ", CASE WHEN NOT td.", ", pg_catalog.unnest(ARRAY[NULL::uuid] || CASE WHEN NOT td.");
        sql = UnaSolaVez(sql, "'CategoriaEspecialSalud' THEN (", "'CategoriaEspecialSalud' THEN ARRAY(");
        sql = UnaSolaVez(sql, "LIMIT 1", "");
        sql = UnaSolaVez(sql, ") END", ") ELSE ARRAY[]::uuid[] END)");
        migrationBuilder.Sql(sql);
    }

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("DROP FUNCTION public.app_inbound_documentos_autorizados_v3(uuid);");
}
