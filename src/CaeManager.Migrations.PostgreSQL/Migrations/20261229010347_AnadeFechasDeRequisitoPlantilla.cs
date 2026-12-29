using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <inheritdoc />
    public partial class AnadeFechasDeRequisitoPlantilla : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(PropietarioFuncionesInbound.Comprobar);

            migrationBuilder.AddColumn<DateTime>(
                name: "AnadidoEnUtc",
                table: "RequisitosPlantilla",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "CreadoEnUtc",
                table: "RequisitosPlantilla",
                type: "timestamp with time zone",
                nullable: true);

            // No fijar now() en ADD COLUMN. Una fecha desconocida no acredita antigüedad y
            // el catálogo tampoco debe retener el reloj de la migración como attmissingval.
            migrationBuilder.Sql("""
                WITH altas AS (
                    SELECT a."TenantId", a."EntidadId", min(a."FechaUtc") AS fecha
                      FROM public."RegistrosAuditoria" a
                     WHERE a."EntidadTipo" = 'RequisitoPlantilla' AND a."Accion" = 'Creado'
                     GROUP BY a."TenantId", a."EntidadId"
                    HAVING count(*) = 1
                )
                UPDATE public."RequisitosPlantilla" r
                   SET "CreadoEnUtc" = now(),
                       "AnadidoEnUtc" = (SELECT fecha FROM altas a
                                          WHERE a."TenantId" = r."TenantId" AND a."EntidadId" = r."Id");

                ALTER TABLE public."RequisitosPlantilla"
                    ALTER COLUMN "CreadoEnUtc" SET NOT NULL,
                    ALTER COLUMN "CreadoEnUtc" SET DEFAULT now(),
                    ALTER COLUMN "AnadidoEnUtc" SET DEFAULT now();
                """);
            migrationBuilder.Sql(ResguardoInbound.Recuperar("resguardo_inbound_08", "RequisitosPlantilla",
                "t.\"PlantillaId\" = r.\"PlantillaId\" AND t.\"TipoDocumentoId\" = r.\"TipoDocumentoId\"",
                "CreadoEnUtc", "AnadidoEnUtc"));
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(ResguardoInbound.Guardar("resguardo_inbound_08", "RequisitosPlantilla",
                """
                "PlantillaId", "TipoDocumentoId", "CreadoEnUtc", "AnadidoEnUtc"
                """, "true"));

            migrationBuilder.DropColumn(
                name: "AnadidoEnUtc",
                table: "RequisitosPlantilla");

            migrationBuilder.DropColumn(
                name: "CreadoEnUtc",
                table: "RequisitosPlantilla");
        }
    }
}
