using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    public partial class AnadeInvitacionesAltaTecInbound : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "InvitacionesAltaTecInbound",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ContratoAccesoId = table.Column<Guid>(type: "uuid", nullable: false),
                    Estado = table.Column<string>(type: "text", nullable: false),
                    SolicitadaEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UltimoIntentoEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    EnviadaEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Intentos = table.Column<int>(type: "integer", nullable: false),
                    Version = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_InvitacionesAltaTecInbound", x => x.Id);
                    table.CheckConstraint("CK_InvitacionesAltaTecInbound_Estado", """
                        ("Estado" = 'Pendiente' AND "Intentos" = 0 AND "UltimoIntentoEnUtc" IS NULL AND "EnviadaEnUtc" IS NULL)
                        OR ("Intentos" > 0 AND "UltimoIntentoEnUtc" IS NOT NULL AND "UltimoIntentoEnUtc" >= "SolicitadaEnUtc"
                            AND (("Estado" IN ('ResultadoIncierto', 'Fallida') AND "EnviadaEnUtc" IS NULL)
                                OR ("Estado" = 'Enviada' AND "EnviadaEnUtc" IS NOT NULL AND "EnviadaEnUtc" >= "UltimoIntentoEnUtc")))
                        """.ReplaceLineEndings("\n"));
                });

            migrationBuilder.CreateIndex("UX_InvitacionesAltaTecInbound_Contrato", "InvitacionesAltaTecInbound",
                new[] { "TenantId", "ContratoAccesoId" }, unique: true);

            migrationBuilder.Sql("""
                ALTER TABLE public."InvitacionesAltaTecInbound" ENABLE ROW LEVEL SECURITY;
                ALTER TABLE ONLY public."InvitacionesAltaTecInbound" FORCE ROW LEVEL SECURITY;
                CREATE POLICY aislamiento_tenant ON public."InvitacionesAltaTecInbound"
                    USING ("TenantId" = (SELECT public.app_ctx_tenant_id()))
                    WITH CHECK ("TenantId" = (SELECT public.app_ctx_tenant_id()));

                REVOKE ALL ON TABLE public."InvitacionesAltaTecInbound"
                    FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
                GRANT SELECT, INSERT ON TABLE public."InvitacionesAltaTecInbound" TO cae_app_runtime;
                GRANT UPDATE ("Estado", "UltimoIntentoEnUtc", "EnviadaEnUtc", "Intentos", "Version")
                    ON TABLE public."InvitacionesAltaTecInbound" TO cae_app_runtime;
                """);

            // La tabla nace vacía. Dejamos el SHARE ROW EXCLUSIVE implícito sobre ContratosAcceso para el final.
            migrationBuilder.AddForeignKey(
                name: "FK_InvitacionesAltaTecInbound_Contrato",
                table: "InvitacionesAltaTecInbound",
                columns: new[] { "TenantId", "ContratoAccesoId" },
                principalTable: "ContratosAcceso",
                principalColumns: new[] { "TenantId", "Id" },
                onDelete: ReferentialAction.Cascade);
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Tras esperar al candado, el recuento debe ver también las altas que acaban de confirmarse.
            migrationBuilder.Sql("""
                DO $aislamiento$
                BEGIN
                    IF pg_catalog.current_setting('transaction_isolation') <> 'read committed' THEN
                        RAISE EXCEPTION 'AnadeInvitacionesAltaTecInbound solo se revierte en READ COMMITTED.' USING ERRCODE = '25000';
                    END IF;
                END
                $aislamiento$;
                LOCK TABLE public."InvitacionesAltaTecInbound" IN ACCESS EXCLUSIVE MODE;
                ALTER TABLE ONLY public."InvitacionesAltaTecInbound" NO FORCE ROW LEVEL SECURITY;
                DO $migracion$
                BEGIN
                    IF pg_catalog.row_security_active('public."InvitacionesAltaTecInbound"'::regclass) THEN
                        RAISE EXCEPTION 'El migrador no ve las invitaciones de todos los Tenants propietarios.' USING ERRCODE = '42501';
                    END IF;
                    IF EXISTS (SELECT 1 FROM public."InvitacionesAltaTecInbound") THEN
                        RAISE EXCEPTION 'No se pueden descartar las invitaciones al alta de un Tenant TEC.';
                    END IF;
                END
                $migracion$;
                """);

            migrationBuilder.DropTable("InvitacionesAltaTecInbound");
        }
    }
}
