using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <inheritdoc />
    public partial class AnadeLecturasVegaAdjunto : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Aditiva y nula: la rellenan solo las dos ingestas (correo y WhatsApp) desde esta versión. Los adjuntos
            // anteriores quedan con null y la lectura en segundo plano no los lee. Las concesiones de AdjuntosMensaje son
            // de tabla (LineaBaseCompactada), así que la columna las hereda sin GRANT propio.
            migrationBuilder.AddColumn<DateTime>(
                name: "FechaIngestaUtc",
                table: "AdjuntosMensaje",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "LecturasVegaAdjunto",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    AdjuntoMensajeId = table.Column<Guid>(type: "uuid", nullable: false),
                    Resultado = table.Column<int>(type: "integer", nullable: false),
                    EsCae = table.Column<bool>(type: "boolean", nullable: true),
                    TipoDetectado = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: true),
                    TipoDocumentoPropuestoId = table.Column<Guid>(type: "uuid", nullable: true),
                    Confianza = table.Column<int>(type: "integer", nullable: false),
                    DuenoTrabajadorId = table.Column<Guid>(type: "uuid", nullable: true),
                    DuenoEmpresaId = table.Column<Guid>(type: "uuid", nullable: true),
                    Modelo = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    MotivoFallo = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    LeidaEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LecturasVegaAdjunto", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_LecturasVegaAdjunto_TenantId_AdjuntoMensajeId",
                table: "LecturasVegaAdjunto",
                columns: new[] { "TenantId", "AdjuntoMensajeId" },
                unique: true);

            // Sin relación en el modelo, como RespuestasSugeridas: la FK compuesta con el Tenant hacia el adjunto va en SQL,
            // y para ella AdjuntosMensaje necesita una clave única (Id, TenantId), como AK_Conversaciones_Id_TenantId.
            // La aplicación solo lee e inserta: una lectura no se reescribe ni se borra (se va con su adjunto). Sin
            // concesiones a cae_app_soporte: es lo que Vega leyó del contenido de un tercero (DN-K).
            migrationBuilder.Sql("""
                ALTER TABLE public."AdjuntosMensaje"
                    ADD CONSTRAINT "AK_AdjuntosMensaje_Id_TenantId" UNIQUE ("Id", "TenantId");

                ALTER TABLE public."LecturasVegaAdjunto"
                    ADD CONSTRAINT "FK_LecturasVegaAdjunto_AdjuntosMensaje_Tenant"
                        FOREIGN KEY ("AdjuntoMensajeId", "TenantId")
                        REFERENCES public."AdjuntosMensaje"("Id", "TenantId") ON DELETE CASCADE;

                ALTER TABLE public."LecturasVegaAdjunto" ENABLE ROW LEVEL SECURITY;
                ALTER TABLE ONLY public."LecturasVegaAdjunto" FORCE ROW LEVEL SECURITY;
                CREATE POLICY aislamiento_tenant ON public."LecturasVegaAdjunto"
                    USING ("TenantId" = (SELECT public.app_ctx_tenant_id()))
                    WITH CHECK ("TenantId" = (SELECT public.app_ctx_tenant_id()));
                REVOKE ALL ON TABLE public."LecturasVegaAdjunto" FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
                GRANT SELECT, INSERT ON TABLE public."LecturasVegaAdjunto" TO cae_app_runtime;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "LecturasVegaAdjunto");

            migrationBuilder.Sql("""ALTER TABLE public."AdjuntosMensaje" DROP CONSTRAINT "AK_AdjuntosMensaje_Id_TenantId";""");

            migrationBuilder.DropColumn(
                name: "FechaIngestaUtc",
                table: "AdjuntosMensaje");
        }
    }
}
