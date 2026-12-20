using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>
    /// Constancia de que la Empresa contratista continuó sin dar la autorización única en su primer acceso. Solo altas: el
    /// runtime lee e inserta, y nadie actualiza ni borra. Ninguna función de lectura la consulta: no da ni quita permiso.
    /// </summary>
    public partial class AnadeContinuacionSinAutorizacion : Migration
    {
        public const string Seguridad =
            """
            ALTER TABLE public."ContinuacionesSinAutorizacion" ENABLE ROW LEVEL SECURITY;
            ALTER TABLE ONLY public."ContinuacionesSinAutorizacion" FORCE ROW LEVEL SECURITY;
            CREATE POLICY aislamiento_tenant ON public."ContinuacionesSinAutorizacion"
                USING ("TenantId" = (SELECT public.app_ctx_tenant_id()))
                WITH CHECK ("TenantId" = (SELECT public.app_ctx_tenant_id()));
            REVOKE ALL ON TABLE public."ContinuacionesSinAutorizacion" FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
            GRANT SELECT, INSERT ON TABLE public."ContinuacionesSinAutorizacion" TO cae_app_runtime;
            GRANT SELECT ON TABLE public."ContinuacionesSinAutorizacion" TO cae_app_soporte;
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ContinuacionesSinAutorizacion",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ContinuadoPorUsuarioId = table.Column<Guid>(type: "uuid", nullable: false),
                    ContinuadoEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    VersionTexto = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ContinuacionesSinAutorizacion", x => x.Id);
                    table.CheckConstraint("CK_ContinuacionesSinAutorizacion_VersionTextoNoVacia", "btrim(\"VersionTexto\") <> ''");
                });

            migrationBuilder.CreateIndex(
                name: "IX_ContinuacionesSinAutorizacion_UnaPorTenantYVersion",
                table: "ContinuacionesSinAutorizacion",
                columns: new[] { "TenantId", "VersionTexto" },
                unique: true);

            migrationBuilder.Sql(Seguridad);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ContinuacionesSinAutorizacion");
        }
    }
}
