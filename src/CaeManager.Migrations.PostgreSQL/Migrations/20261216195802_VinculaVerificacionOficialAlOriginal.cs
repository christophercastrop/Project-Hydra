using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <inheritdoc />
    public partial class VinculaVerificacionOficialAlOriginal : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "HuellaOriginalSha256",
                table: "VerificacionesDocumentoOficial",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddCheckConstraint(
                name: "CK_VerificacionOficial_ReversionSinHuella",
                table: "VerificacionesDocumentoOficial",
                sql: "\"HuellaOriginalSha256\" IS NULL");
            migrationBuilder.DropCheckConstraint(
                name: "CK_VerificacionOficial_ReversionSinHuella",
                table: "VerificacionesDocumentoOficial");
            migrationBuilder.DropColumn(
                name: "HuellaOriginalSha256",
                table: "VerificacionesDocumentoOficial");
        }
    }
}
