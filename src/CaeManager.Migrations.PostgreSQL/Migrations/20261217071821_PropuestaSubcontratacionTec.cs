using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <inheritdoc />
    public partial class PropuestaSubcontratacionTec : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "PropuestasSubcontratacionTec",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantTceId = table.Column<Guid>(type: "uuid", nullable: false),
                    ContratoAccesoId = table.Column<Guid>(type: "uuid", nullable: false),
                    CentroId = table.Column<Guid>(type: "uuid", nullable: false),
                    EmpresaPropiaId = table.Column<Guid>(type: "uuid", nullable: false),
                    EmpresaPropuestaId = table.Column<Guid>(type: "uuid", nullable: false),
                    IdentificacionFiscal = table.Column<string>(type: "character varying(9)", maxLength: 9, nullable: false),
                    ContactoNombre = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    ContactoCorreo = table.Column<string>(type: "character varying(254)", maxLength: 254, nullable: false),
                    FechaAltaSolicitada = table.Column<DateOnly>(type: "date", nullable: false),
                    PropuestaPorUsuarioId = table.Column<Guid>(type: "uuid", nullable: false),
                    PropuestaEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    RetiradaPorUsuarioId = table.Column<Guid>(type: "uuid", nullable: true),
                    RetiradaEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PropuestasSubcontratacionTec", x => x.Id);
                    table.CheckConstraint("CK_PropuestaSubcontratacionTec_Datos", "\"TenantId\" <> \"TenantTceId\" AND \"EmpresaPropiaId\" <> \"EmpresaPropuestaId\"\nAND \"IdentificacionFiscal\" COLLATE \"C\" ~ '^[A-Z0-9]{9}$'\nAND btrim(\"ContactoNombre\") <> '' AND btrim(\"ContactoCorreo\") <> ''\nAND \"ContactoNombre\" !~ '[[:cntrl:]]' AND \"ContactoCorreo\" !~ '[[:cntrl:]]'\nAND isfinite(\"FechaAltaSolicitada\") AND isfinite(\"PropuestaEnUtc\")\nAND \"FechaAltaSolicitada\" >= (\"PropuestaEnUtc\" AT TIME ZONE 'Europe/Madrid')::date\nAND (\"RetiradaPorUsuarioId\" IS NULL) = (\"RetiradaEnUtc\" IS NULL)\nAND (\"RetiradaEnUtc\" IS NULL OR (isfinite(\"RetiradaEnUtc\") AND \"RetiradaEnUtc\" >= \"PropuestaEnUtc\"))");
                    table.ForeignKey(
                        name: "FK_PropuestasSubcontratacionTec_Empresas_TenantId_EmpresaPropi~",
                        columns: x => new { x.TenantId, x.EmpresaPropiaId },
                        principalTable: "Empresas",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PropuestasSubcontratacionTec_Empresas_TenantId_EmpresaPropu~",
                        columns: x => new { x.TenantId, x.EmpresaPropuestaId },
                        principalTable: "Empresas",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_PropuestasSubcontratacionTec_TenantId_ContratoAccesoId_Iden~",
                table: "PropuestasSubcontratacionTec",
                columns: new[] { "TenantId", "ContratoAccesoId", "IdentificacionFiscal" },
                unique: true,
                filter: "\"RetiradaEnUtc\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_PropuestasSubcontratacionTec_TenantId_EmpresaPropiaId",
                table: "PropuestasSubcontratacionTec",
                columns: new[] { "TenantId", "EmpresaPropiaId" });

            migrationBuilder.CreateIndex(
                name: "IX_PropuestasSubcontratacionTec_TenantId_EmpresaPropuestaId",
                table: "PropuestasSubcontratacionTec",
                columns: new[] { "TenantId", "EmpresaPropuestaId" });

            migrationBuilder.Sql("""
                ALTER TABLE public."PropuestasSubcontratacionTec" ENABLE ROW LEVEL SECURITY;
                ALTER TABLE ONLY public."PropuestasSubcontratacionTec" FORCE ROW LEVEL SECURITY;
                CREATE POLICY aislamiento_tenant ON public."PropuestasSubcontratacionTec"
                    USING ("TenantId" = (SELECT public.app_ctx_tenant_id())
                        AND (SELECT public.app_es_administrador_del_tenant(
                            public.app_ctx_usuario_id(), public.app_ctx_tenant_id())))
                    WITH CHECK ("TenantId" = (SELECT public.app_ctx_tenant_id())
                        AND (SELECT public.app_es_administrador_del_tenant(
                            public.app_ctx_usuario_id(), public.app_ctx_tenant_id()))
                        AND coalesce("RetiradaPorUsuarioId", "PropuestaPorUsuarioId") = (SELECT public.app_ctx_usuario_id()));
                REVOKE ALL ON TABLE public."PropuestasSubcontratacionTec"
                    FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
                GRANT SELECT, INSERT, UPDATE ("RetiradaPorUsuarioId", "RetiradaEnUtc")
                    ON TABLE public."PropuestasSubcontratacionTec" TO cae_app_runtime;

                CREATE FUNCTION public.app_proteger_propuesta_subcontratacion_tec() RETURNS trigger
                LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp AS $guardia$
                DECLARE
                    hoy date := (statement_timestamp() AT TIME ZONE 'Europe/Madrid')::date;
                BEGIN
                    IF TG_OP = 'UPDATE' THEN
                        IF OLD."RetiradaEnUtc" IS NOT NULL OR NEW."RetiradaEnUtc" IS NULL
                            OR NEW."RetiradaEnUtc" > clock_timestamp()
                            OR NEW."RetiradaPorUsuarioId" IS DISTINCT FROM public.app_ctx_usuario_id()
                            OR (to_jsonb(OLD) - 'RetiradaEnUtc' - 'RetiradaPorUsuarioId')
                                IS DISTINCT FROM (to_jsonb(NEW) - 'RetiradaEnUtc' - 'RetiradaPorUsuarioId') THEN
                            RAISE EXCEPTION 'Solo se permite retirar una propuesta pendiente.' USING ERRCODE = '23514';
                        END IF;
                        RETURN NEW;
                    END IF;

                    IF NEW."RetiradaEnUtc" IS NOT NULL OR NEW."PropuestaPorUsuarioId" IS DISTINCT FROM public.app_ctx_usuario_id()
                        OR NEW."FechaAltaSolicitada" < hoy OR NEW."PropuestaEnUtc" > clock_timestamp()
                        OR NOT EXISTS (SELECT 1 FROM public.app_inbound_tec_participacion_asignable(NEW."ContratoAccesoId")
                                       WHERE "ContratoAccesoId" = NEW."ContratoAccesoId") THEN
                        RAISE EXCEPTION 'La propuesta de subcontratación no está disponible.' USING ERRCODE = '23514';
                    END IF;
                    IF NOT EXISTS (
                        SELECT 1 FROM public.app_inbound_tec_contratos_vinculados() c
                        JOIN public.app_inbound_tec_participacion_vigente() p USING ("ContratoAccesoId")
                        WHERE c."TenantTceId" = NEW."TenantTceId" AND c."ContratoAccesoId" = NEW."ContratoAccesoId"
                            AND c."CentroId" = NEW."CentroId" AND p."ParticipacionVigente"
                            AND c."Estado" = 'Activo' AND c."FechaCierreReal" IS NULL AND c."FechaInicio" <= hoy
                            AND (c."FechaFin" IS NULL OR c."FechaFin" >= NEW."FechaAltaSolicitada"))
                    OR NOT EXISTS (
                        SELECT 1 FROM public."Empresas" e
                        WHERE e."TenantId" = NEW."TenantId" AND e."EsPropia" AND NOT e."EstaEliminado"
                        HAVING count(*) = 1 AND bool_and(e."Id" = NEW."EmpresaPropiaId"
                            AND e."Cif" IS NOT NULL AND e."Cif" <> NEW."IdentificacionFiscal"))
                    OR NOT EXISTS (
                        SELECT 1 FROM public."Empresas" e
                        WHERE e."TenantId" = NEW."TenantId" AND NOT e."EsPropia" AND NOT e."EstaEliminado"
                            AND e."Id" = NEW."EmpresaPropuestaId" AND e."Cif" = NEW."IdentificacionFiscal") THEN
                        RAISE EXCEPTION 'La propuesta de subcontratación no está disponible.' USING ERRCODE = '23514';
                    END IF;
                    RETURN NEW;
                END;
                $guardia$;
                REVOKE ALL ON FUNCTION public.app_proteger_propuesta_subcontratacion_tec() FROM PUBLIC;
                CREATE TRIGGER proteger_propuesta_subcontratacion_tec
                    BEFORE INSERT OR UPDATE ON public."PropuestasSubcontratacionTec"
                    FOR EACH ROW EXECUTE FUNCTION public.app_proteger_propuesta_subcontratacion_tec();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $aislamiento$
                BEGIN
                    IF pg_catalog.current_setting('transaction_isolation') <> 'read committed' THEN
                        RAISE EXCEPTION 'La reversión de propuestas requiere READ COMMITTED.';
                    END IF;
                END;
                $aislamiento$;
                LOCK TABLE public."PropuestasSubcontratacionTec" IN ACCESS EXCLUSIVE MODE;
                ALTER TABLE ONLY public."PropuestasSubcontratacionTec" NO FORCE ROW LEVEL SECURITY;
                DO $proteger$
                BEGIN
                    IF pg_catalog.row_security_active('public."PropuestasSubcontratacionTec"'::regclass)
                       OR EXISTS (SELECT 1 FROM public."PropuestasSubcontratacionTec") THEN
                        RAISE EXCEPTION 'No se puede perder el historial de propuestas de subcontratación.';
                    END IF;
                END;
                $proteger$;
                """);
            migrationBuilder.DropTable(
                name: "PropuestasSubcontratacionTec");
            migrationBuilder.Sql("DROP FUNCTION public.app_proteger_propuesta_subcontratacion_tec();");
        }
    }
}
