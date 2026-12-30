using Microsoft.EntityFrameworkCore.Migrations;

namespace CaeManager.Migrations.PostgreSQL.Migrations;

public partial class HistorialMarcaIdentidadInbound : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
        => migrationBuilder.Sql(Aplicar);

    protected override void Down(MigrationBuilder migrationBuilder)
        => migrationBuilder.Sql(Revertir);
}
