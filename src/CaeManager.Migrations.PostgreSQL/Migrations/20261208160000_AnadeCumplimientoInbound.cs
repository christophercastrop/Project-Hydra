using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    public partial class AnadeCumplimientoInbound : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "EstadosCumplimientoInbound",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ContratoAccesoId = table.Column<Guid>(type: "uuid", nullable: false),
                    ParticipacionId = table.Column<Guid>(type: "uuid", nullable: false),
                    EmpresaContratistaId = table.Column<Guid>(type: "uuid", nullable: false),
                    TrabajadorOrigenId = table.Column<Guid>(type: "uuid", nullable: false),
                    TipoDocumentoId = table.Column<Guid>(type: "uuid", nullable: false),
                    Estado = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: true),
                    Causa = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: true),
                    Vencimiento = table.Column<DateOnly>(type: "date", nullable: true),
                    Revision = table.Column<int>(type: "integer", nullable: false),
                    SoloEstadoActual = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_EstadosCumplimientoInbound", x => x.Id);
                    table.UniqueConstraint("AK_EstadosCumplimientoInbound_TenantId_Id", x => new { x.TenantId, x.Id });
                    table.ForeignKey("FK_EstadosCumplimientoInbound_Participacion",
                        x => new { x.TenantId, x.ParticipacionId, x.ContratoAccesoId, x.EmpresaContratistaId },
                        "ParticipacionesContratoAcceso", new[] { "TenantId", "Id", "ContratoAccesoId", "EmpresaContratistaId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "CambiosCumplimientoInbound",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    EstadoCumplimientoId = table.Column<Guid>(type: "uuid", nullable: false),
                    FechaEfecto = table.Column<DateOnly>(type: "date", nullable: false),
                    Estado = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: true),
                    Causa = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: true),
                    Vencimiento = table.Column<DateOnly>(type: "date", nullable: true),
                    Revision = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CambiosCumplimientoInbound", x => x.Id);
                    table.ForeignKey("FK_CambiosCumplimientoInbound_Estado", x => new { x.TenantId, x.EstadoCumplimientoId },
                        "EstadosCumplimientoInbound", new[] { "TenantId", "Id" }, onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex("UX_EstadosCumplimientoInbound_Requisito", "EstadosCumplimientoInbound",
                new[] { "TenantId", "ContratoAccesoId", "ParticipacionId", "TrabajadorOrigenId", "TipoDocumentoId" }, unique: true);
            migrationBuilder.CreateIndex("IX_EstadosCumplimientoInbound_Participacion", "EstadosCumplimientoInbound",
                new[] { "TenantId", "ParticipacionId", "ContratoAccesoId", "EmpresaContratistaId" });
            migrationBuilder.CreateIndex("UX_CambiosCumplimientoInbound_Revision", "CambiosCumplimientoInbound",
                new[] { "TenantId", "EstadoCumplimientoId", "Revision" }, unique: true);

            migrationBuilder.Sql("""
                ALTER TABLE public."EstadosCumplimientoInbound" ENABLE ROW LEVEL SECURITY;
                ALTER TABLE ONLY public."EstadosCumplimientoInbound" FORCE ROW LEVEL SECURITY;
                CREATE POLICY aislamiento_tenant ON public."EstadosCumplimientoInbound"
                    USING ("TenantId" = (SELECT public.app_ctx_tenant_id()))
                    WITH CHECK ("TenantId" = (SELECT public.app_ctx_tenant_id()));
                REVOKE ALL ON TABLE public."EstadosCumplimientoInbound" FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
                GRANT SELECT, INSERT ON TABLE public."EstadosCumplimientoInbound" TO cae_app_runtime;
                GRANT UPDATE ("Estado", "Causa", "Vencimiento", "Revision") ON TABLE public."EstadosCumplimientoInbound" TO cae_app_runtime;
                GRANT UPDATE ("SoloEstadoActual") ON TABLE public."EstadosCumplimientoInbound" TO cae_app_runtime;

                ALTER TABLE public."CambiosCumplimientoInbound" ENABLE ROW LEVEL SECURITY;
                ALTER TABLE ONLY public."CambiosCumplimientoInbound" FORCE ROW LEVEL SECURITY;
                CREATE POLICY aislamiento_tenant ON public."CambiosCumplimientoInbound"
                    USING ("TenantId" = (SELECT public.app_ctx_tenant_id()))
                    WITH CHECK ("TenantId" = (SELECT public.app_ctx_tenant_id()));
                REVOKE ALL ON TABLE public."CambiosCumplimientoInbound" FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
                GRANT SELECT, INSERT ON TABLE public."CambiosCumplimientoInbound" TO cae_app_runtime;

                CREATE FUNCTION public.cumplimiento_inbound_solo_insercion() RETURNS trigger
                LANGUAGE plpgsql
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
                BEGIN
                    IF TG_OP = 'DELETE' THEN
                        IF EXISTS (SELECT 1 FROM pg_catalog.pg_roles r WHERE r.rolname = current_user AND r.rolsuper) THEN
                            RETURN OLD;
                        END IF;
                        RAISE EXCEPTION 'CambiosCumplimientoInbound es de solo inserción: una fila no se borra' USING ERRCODE = '42501';
                    END IF;
                    RAISE EXCEPTION 'CambiosCumplimientoInbound es de solo inserción: una corrección es otra fila' USING ERRCODE = '42501';
                END
                $$;
                REVOKE ALL ON FUNCTION public.cumplimiento_inbound_solo_insercion() FROM PUBLIC;

                CREATE TRIGGER cumplimiento_inbound_solo_insercion
                    BEFORE UPDATE OR DELETE ON public."CambiosCumplimientoInbound"
                    FOR EACH ROW EXECUTE FUNCTION public.cumplimiento_inbound_solo_insercion();
                """);
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                LOCK TABLE public."EstadosCumplimientoInbound" IN ACCESS EXCLUSIVE MODE;
                LOCK TABLE public."CambiosCumplimientoInbound" IN ACCESS EXCLUSIVE MODE;
                ALTER TABLE ONLY public."EstadosCumplimientoInbound" NO FORCE ROW LEVEL SECURITY;
                ALTER TABLE ONLY public."CambiosCumplimientoInbound" NO FORCE ROW LEVEL SECURITY;
                DO $migracion$
                BEGIN
                    IF pg_catalog.row_security_active('public."EstadosCumplimientoInbound"'::regclass)
                        OR pg_catalog.row_security_active('public."CambiosCumplimientoInbound"'::regclass) THEN
                        RAISE EXCEPTION 'El rol % sigue sujeto a RLS y no puede comprobar el historial Inbound.', current_user
                            USING ERRCODE = '42501';
                    END IF;
                    IF EXISTS (SELECT 1 FROM public."EstadosCumplimientoInbound")
                        OR EXISTS (SELECT 1 FROM public."CambiosCumplimientoInbound") THEN
                        RAISE EXCEPTION 'AnadeCumplimientoInbound no se revierte con datos de cumplimiento Inbound.';
                    END IF;
                END
                $migracion$;
                """);
            migrationBuilder.DropTable("CambiosCumplimientoInbound");
            migrationBuilder.Sql("DROP FUNCTION IF EXISTS public.cumplimiento_inbound_solo_insercion();");
            migrationBuilder.DropTable("EstadosCumplimientoInbound");
        }
    }
}
