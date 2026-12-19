using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <inheritdoc />
    public partial class PeriodoLiquidacionSombraInbound : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "MesesAtrasLiquidacionSombra",
                table: "RequisitosPlantilla",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PerfilLiquidacionSombra",
                table: "RequisitosPlantilla",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_RequisitosPlantilla_MesesAtrasLiquidacionSombra",
                table: "RequisitosPlantilla",
                sql: "(\"MesesAtrasLiquidacionSombra\" IS NULL AND \"PerfilLiquidacionSombra\" IS NULL)\nOR (\"MesesAtrasLiquidacionSombra\" IS NOT NULL AND \"PerfilLiquidacionSombra\" IS NOT NULL\n    AND \"MesesAtrasLiquidacionSombra\" BETWEEN 0 AND 120\n    AND \"PerfilLiquidacionSombra\" IN ('Rnt', 'Rlc') AND \"Entidad\" = 'Empresa' AND \"AmbitoDocumento\" = 'GeneralTec')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Validar todas las filas bajo el bloqueo del ALTER TABLE antes de retirar datos de configuración.
            migrationBuilder.AddCheckConstraint(
                name: "CK_RequisitosPlantilla_ReversionSinPeriodoSombra",
                table: "RequisitosPlantilla",
                sql: "\"MesesAtrasLiquidacionSombra\" IS NULL AND \"PerfilLiquidacionSombra\" IS NULL");

            migrationBuilder.DropCheckConstraint(
                name: "CK_RequisitosPlantilla_ReversionSinPeriodoSombra",
                table: "RequisitosPlantilla");

            migrationBuilder.DropCheckConstraint(
                name: "CK_RequisitosPlantilla_MesesAtrasLiquidacionSombra",
                table: "RequisitosPlantilla");

            migrationBuilder.DropColumn(
                name: "MesesAtrasLiquidacionSombra",
                table: "RequisitosPlantilla");

            migrationBuilder.DropColumn(
                name: "PerfilLiquidacionSombra",
                table: "RequisitosPlantilla");
        }
    }
}
