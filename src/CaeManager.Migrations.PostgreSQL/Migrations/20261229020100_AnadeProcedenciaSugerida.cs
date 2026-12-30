using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations;

public partial class AnadeProcedenciaSugerida : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            ALTER TABLE public."RespuestasSugeridas" ADD COLUMN "HuellaFuentesMacro" character varying(64);
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            ALTER TABLE public."RespuestasSugeridas" DROP COLUMN "HuellaFuentesMacro";
            """);
    }
}
