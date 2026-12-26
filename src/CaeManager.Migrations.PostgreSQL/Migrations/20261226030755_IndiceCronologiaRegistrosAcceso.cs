using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>
    /// La bitácora de ingresos empareja cada entrada con el movimiento siguiente del mismo Trabajador en el mismo Centro de
    /// Trabajo; con este índice lo busca directamente. La versión anterior de la aplicación funciona igual con él y sin él.
    /// <c>CREATE INDEX</c> normal, dentro de la transacción: mientras dura, los registros de portería nuevos esperan y las
    /// lecturas no. En un banco local con 196.290 registros inventados tardó menos de un segundo.
    /// </summary>
    public partial class IndiceCronologiaRegistrosAcceso : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_RegistrosAcceso_CronologiaPorTrabajador",
                table: "RegistrosAcceso",
                columns: new[] { "TenantId", "CentroId", "TenantOrigenId", "TrabajadorOrigenId", "OcurridoEnUtc" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_RegistrosAcceso_CronologiaPorTrabajador",
                table: "RegistrosAcceso");
        }
    }
}
