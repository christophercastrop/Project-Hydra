using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <inheritdoc />
    public partial class AnadePlantillasCredencial : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "PlantillasCredencial",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TextoLibre = table.Column<string>(type: "character varying(60)", maxLength: 60, nullable: true),
                    ActualizadaPorUsuarioId = table.Column<Guid>(type: "uuid", nullable: false),
                    ActualizadaEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CamposOpcionales = table.Column<List<string>>(type: "text[]", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    Version = table.Column<Guid>(type: "uuid", nullable: false),
                    CreadoEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    EstaEliminado = table.Column<bool>(type: "boolean", nullable: false),
                    EliminadoEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    EliminadoPorUsuarioId = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PlantillasCredencial", x => x.Id);
                    table.CheckConstraint("CK_PlantillasCredencial_SoloCamposPermitidos", "\"CamposOpcionales\" <@ ARRAY['Foto', 'EmpresaContratista', 'CentrosAutorizados', 'FechaValidez', 'DocumentoIdentidadParcial', 'LogotipoCliente', 'TelefonoEmergenciasCentro', 'TextoLibre']::text[]");
                    table.CheckConstraint("CK_PlantillasCredencial_TextoLibreCoherente", "CASE WHEN 'TextoLibre' = ANY (\"CamposOpcionales\") THEN \"TextoLibre\" IS NOT NULL AND btrim(\"TextoLibre\") <> '' ELSE \"TextoLibre\" IS NULL END");
                });

            migrationBuilder.CreateIndex(
                name: "IX_PlantillasCredencial_TenantId",
                table: "PlantillasCredencial",
                column: "TenantId",
                unique: true);

            // RLS con el patrón exacto de CredencialesAcceso y RegistrosAcceso. El runtime lee, da de alta la del Tenant y
            // edita solo la configuración (UPDATE por columna, también Version para la concurrencia optimista); sin DELETE:
            // la plantilla se reconfigura, no se borra. Soporte y aprovisionamiento no la tocan.
            migrationBuilder.Sql("""
                ALTER TABLE public."PlantillasCredencial" ENABLE ROW LEVEL SECURITY;
                ALTER TABLE ONLY public."PlantillasCredencial" FORCE ROW LEVEL SECURITY;
                CREATE POLICY aislamiento_tenant ON public."PlantillasCredencial"
                    USING ("TenantId" = (SELECT public.app_ctx_tenant_id()))
                    WITH CHECK ("TenantId" = (SELECT public.app_ctx_tenant_id()));
                REVOKE ALL ON TABLE public."PlantillasCredencial" FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
                GRANT SELECT, INSERT ON TABLE public."PlantillasCredencial" TO cae_app_runtime;
                GRANT UPDATE ("CamposOpcionales", "TextoLibre", "ActualizadaPorUsuarioId", "ActualizadaEnUtc", "Version")
                    ON TABLE public."PlantillasCredencial" TO cae_app_runtime;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "PlantillasCredencial");
        }
    }
}
