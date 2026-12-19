using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <inheritdoc />
    public partial class AnadeNombresAlternativosCentro : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "CentrosAlias",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CentroId = table.Column<Guid>(type: "uuid", nullable: false),
                    Texto = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    TextoNormalizado = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Clase = table.Column<int>(type: "integer", nullable: false),
                    Origen = table.Column<int>(type: "integer", nullable: false),
                    ConfirmadoPorUsuarioId = table.Column<Guid>(type: "uuid", nullable: false),
                    ConfirmadoEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CentrosAlias", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CentrosAlias_Centros_TenantId_CentroId",
                        columns: x => new { x.TenantId, x.CentroId },
                        principalTable: "Centros",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_CentrosAlias_TenantId_CentroId_TextoNormalizado",
                table: "CentrosAlias",
                columns: new[] { "TenantId", "CentroId", "TextoNormalizado" },
                unique: true);

            // Los nombres que el equipo apunta en un Centro son del Tenant propietario del Centro, con la misma política por
            // Tenant que el resto de sus tablas. El runtime los lee, los apunta y los quita; nunca los cambia, así que no hay
            // UPDATE. Soporte TALVEG solo los lee, como el resto de datos del Centro: las búsquedas de Centros consultan esta
            // tabla, y sin el permiso fallarían enteras en una Sesión Privilegiada. Aprovisionamiento no tiene acceso.
            migrationBuilder.Sql("""
                ALTER TABLE public."CentrosAlias" ENABLE ROW LEVEL SECURITY;
                ALTER TABLE ONLY public."CentrosAlias" FORCE ROW LEVEL SECURITY;
                CREATE POLICY aislamiento_tenant ON public."CentrosAlias"
                    USING ("TenantId" = (SELECT public.app_ctx_tenant_id()))
                    WITH CHECK ("TenantId" = (SELECT public.app_ctx_tenant_id()));
                REVOKE ALL ON TABLE public."CentrosAlias" FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
                GRANT SELECT, INSERT, DELETE ON TABLE public."CentrosAlias" TO cae_app_runtime;
                GRANT SELECT ON TABLE public."CentrosAlias" TO cae_app_soporte;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "CentrosAlias");
        }
    }
}
