using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    public partial class CriterioOficialVeredictoInbound : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Una decisión histórica no acredita el criterio vigente al registrarla.
            migrationBuilder.AddColumn<string>(
                name: "CriterioOficial",
                table: "VeredictosInbound",
                type: "text",
                nullable: true);
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "CriterioOficial",
                table: "VeredictosInbound");
        }
    }
}
