using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>
    /// El nivel máximo de subcontrata de un contrato de acceso pasa de 0..3 a 0..5 (DECISION_LOG 3585). Solo cambia el CHECK:
    /// la columna ya era un entero anulable y null sigue siendo «sin fijar».
    /// <para>
    /// Ranura anterior: compatible. El código anterior escribe de 0 a 3, que el CHECK nuevo admite, y lee el valor como entero.
    /// </para>
    /// <para>
    /// Down: vuelve al CHECK de 0 a 3 y falla a propósito si hay filas con 4 o 5. No borra ni recorta datos: quien baje la
    /// migración decide antes qué hacer con esos contratos.
    /// </para>
    /// </summary>
    public partial class NivelSubcontrataHastaCinco : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_ContratosAcceso_NivelMaxSubcontrata",
                table: "ContratosAcceso");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ContratosAcceso_NivelMaxSubcontrata",
                table: "ContratosAcceso",
                sql: "\"NivelMaxSubcontrata\" IS NULL OR \"NivelMaxSubcontrata\" BETWEEN 0 AND 5");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_ContratosAcceso_NivelMaxSubcontrata",
                table: "ContratosAcceso");

            // Falla si algún contrato tiene el nivel en 4 o 5: no se recorta en silencio.
            migrationBuilder.AddCheckConstraint(
                name: "CK_ContratosAcceso_NivelMaxSubcontrata",
                table: "ContratosAcceso",
                sql: "\"NivelMaxSubcontrata\" IS NULL OR \"NivelMaxSubcontrata\" BETWEEN 0 AND 3");
        }
    }
}
