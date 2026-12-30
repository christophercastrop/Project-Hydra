using Microsoft.EntityFrameworkCore.Migrations;

namespace CaeManager.Migrations.PostgreSQL.Migrations;

public partial class DistingueAmbitoOriginalInbound : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(AmbitoOriginalAutorizadoInbound.Aplicar);
        migrationBuilder.Sql(GeneralesAceptadosInbound.Aplicar);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(GeneralesAceptadosInbound.Revertir);
        migrationBuilder.Sql(AmbitoOriginalAutorizadoInbound.Revertir);
    }
}
