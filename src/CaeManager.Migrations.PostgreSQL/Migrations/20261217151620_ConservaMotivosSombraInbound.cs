using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <inheritdoc />
    public partial class ConservaMotivosSombraInbound : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "UX_ObservacionesSombra_Variante",
                table: "ObservacionesSombraInbound");

            migrationBuilder.CreateIndex(
                name: "UX_ObservacionesSombra_Variante",
                table: "ObservacionesSombraInbound",
                columns: new[] { "TenantId", "ContratoAccesoId", "TenantOrigenId", "DocumentoOrigenId", "TipoDocumentoId", "HuellaOriginalSha256", "FechaEmision", "FechaVencimiento", "VersionReglas", "Modelo", "VersionPrompt", "OcultaAlGestorCae", "Propuesta", "Motivo" },
                unique: true)
                .Annotation("Npgsql:NullsDistinct", false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "UX_ObservacionesSombra_Variante",
                table: "ObservacionesSombraInbound");

            migrationBuilder.CreateIndex(
                name: "UX_ObservacionesSombra_Variante",
                table: "ObservacionesSombraInbound",
                columns: new[] { "TenantId", "ContratoAccesoId", "TenantOrigenId", "DocumentoOrigenId", "TipoDocumentoId", "HuellaOriginalSha256", "FechaEmision", "FechaVencimiento", "VersionReglas", "Modelo", "VersionPrompt", "OcultaAlGestorCae", "Propuesta" },
                unique: true)
                .Annotation("Npgsql:NullsDistinct", false);
        }
    }
}
