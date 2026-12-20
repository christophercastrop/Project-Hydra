using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <inheritdoc />
    public partial class PropuestaAvisoSuceso : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid[]>(
                name: "EmpresasAlParalizar",
                table: "SucesosPreventivosCentro",
                type: "uuid[]",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "PropuestasAvisoSuceso",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    SucesoId = table.Column<Guid>(type: "uuid", nullable: false),
                    EventoId = table.Column<Guid>(type: "uuid", nullable: false),
                    CambioConfiguracionId = table.Column<Guid>(type: "uuid", nullable: false),
                    Motivo = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    PreparadaEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PropuestasAvisoSuceso", x => x.Id);
                    table.CheckConstraint("CK_PropuestaAvisoSuceso_Datos", "\"Motivo\" IN ('Accidente', 'Paralizacion') AND isfinite(\"PreparadaEnUtc\")");
                    table.ForeignKey(
                        name: "FK_PropuestasAvisoSuceso_SucesosPreventivosCentro_TenantId_Suc~",
                        columns: x => new { x.TenantId, x.SucesoId },
                        principalTable: "SucesosPreventivosCentro",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "UX_PropuestaAvisoSuceso_Evento",
                table: "PropuestasAvisoSuceso",
                columns: new[] { "TenantId", "EventoId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "UX_PropuestaAvisoSuceso_Hecho",
                table: "PropuestasAvisoSuceso",
                columns: new[] { "TenantId", "SucesoId", "Motivo" },
                unique: true);

            migrationBuilder.Sql("""
                GRANT UPDATE ("EmpresasAlParalizar") ON TABLE public."SucesosPreventivosCentro" TO cae_app_runtime;
                CREATE FUNCTION public.app_proteger_presentes_paralizacion() RETURNS trigger
                LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp AS $guardia$
                DECLARE
                    presentes uuid[];
                BEGIN
                    IF TG_OP = 'UPDATE' AND OLD."ParalizadaEnUtc" IS NOT NULL THEN
                        presentes := OLD."EmpresasAlParalizar";
                    ELSIF NEW."ParalizadaEnUtc" IS NOT NULL AND TG_OP = 'INSERT' THEN
                        presentes := NEW."EmpresasPresentesCentro";
                    ELSIF NEW."ParalizadaEnUtc" IS NOT NULL THEN
                        SELECT ARRAY(SELECT DISTINCT x."EmpresaContratistaId" FROM (
                            SELECT DISTINCT ON (r."TenantOrigenId", r."TrabajadorOrigenId") r."EmpresaContratistaId", r."Tipo"
                              FROM public."RegistrosAcceso" r
                             WHERE r."TenantId" = NEW."TenantId" AND r."CentroId" = NEW."CentroId" AND r."OcurridoEnUtc" <= NEW."ParalizadaEnUtc"
                             ORDER BY r."TenantOrigenId", r."TrabajadorOrigenId", r."OcurridoEnUtc" DESC,
                                      r."HoraCorregida" DESC, r."RegistradoEnUtc" DESC, r."Id" DESC
                        ) x WHERE x."Tipo" = 'Entrada' ORDER BY x."EmpresaContratistaId") INTO presentes;
                    END IF;
                    IF NEW."EmpresasAlParalizar" IS DISTINCT FROM presentes THEN
                        RAISE EXCEPTION 'Las presencias al paralizar han cambiado.'
                            USING ERRCODE = '23514', CONSTRAINT = 'CK_SucesoPreventivoCentro_Presencias';
                    END IF;
                    RETURN NEW;
                END
                $guardia$;
                REVOKE ALL ON FUNCTION public.app_proteger_presentes_paralizacion() FROM PUBLIC;
                CREATE TRIGGER "TR_SucesoPreventivoCentro_Presentes" BEFORE INSERT OR UPDATE ON public."SucesosPreventivosCentro"
                    FOR EACH ROW EXECUTE FUNCTION public.app_proteger_presentes_paralizacion();
                ALTER TABLE public."PropuestasAvisoSuceso" ENABLE ROW LEVEL SECURITY;
                ALTER TABLE ONLY public."PropuestasAvisoSuceso" FORCE ROW LEVEL SECURITY;
                CREATE POLICY aislamiento_tenant ON public."PropuestasAvisoSuceso"
                    USING ("TenantId" = (SELECT public.app_ctx_tenant_id()))
                    WITH CHECK ("TenantId" = (SELECT public.app_ctx_tenant_id())
                                AND (SELECT public.app_ctx_usuario_id()) IS NULL AND (SELECT public.app_ctx_valido()));
                REVOKE ALL ON TABLE public."PropuestasAvisoSuceso" FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
                GRANT SELECT, INSERT ON TABLE public."PropuestasAvisoSuceso" TO cae_app_runtime;
                CREATE FUNCTION public.app_proteger_propuesta_aviso_suceso() RETURNS trigger
                LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp AS $guardia$
                BEGIN
                    IF NOT EXISTS (
                        SELECT 1 FROM public."SucesosPreventivosCentro" s
                          JOIN public."EventosBandejaSalida" e ON e."TenantId" = s."TenantId" AND e."AgregadoId" = s."Id"
                          JOIN public."ConfiguracionesInboundTenant" c ON c."TenantId" = s."TenantId"
                          JOIN public."CambiosConfiguracionInbound" h ON h."TenantId" = c."TenantId" AND h."ConfiguracionInboundTenantId" = c."Id"
                         WHERE s."TenantId" = NEW."TenantId" AND s."Id" = NEW."SucesoId" AND s."CerradoEnUtc" IS NULL
                           AND NEW."PreparadaEnUtc" <= clock_timestamp()
                           AND cardinality(CASE WHEN NEW."Motivo" = 'Accidente' THEN s."EmpresasPresentesCentro"
                                                ELSE s."EmpresasAlParalizar" END) > 0
                           AND ((NEW."Motivo" = 'Accidente' AND s."Tipo" = 'Accidente' AND NEW."PreparadaEnUtc" >= s."RegistradoEnUtc")
                                OR (NEW."Motivo" = 'Paralizacion' AND NEW."PreparadaEnUtc" >= s."ParalizadaEnUtc"))
                           AND e."Id" = NEW."EventoId" AND e."Tipo" = 'Inbound.AvisoSucesoSolicitado' AND e."VersionEsquema" = 1
                           AND e."Payload" = jsonb_build_object('SucesoId', s."Id", 'CambioConfiguracionId', h."Id",
                               'Motivo', CASE NEW."Motivo" WHEN 'Accidente' THEN 1 ELSE 2 END)
                           AND NOT c."EstaEliminado" AND c."ModoAccidenteOParalizacion" IN ('SoloProponer', 'Activa')
                           AND h."Ajuste" = 'C-5' AND h."Id" = NEW."CambioConfiguracionId" AND h."ValorNuevo" = c."ModoAccidenteOParalizacion"
                           AND NOT EXISTS (SELECT 1 FROM public."CambiosConfiguracionInbound" siguiente
                                 WHERE siguiente."TenantId" = h."TenantId" AND siguiente."ConfiguracionInboundTenantId" = c."Id"
                                   AND siguiente."Ajuste" = h."Ajuste" AND siguiente."VersionNueva" > h."VersionNueva"))
                    THEN
                        RAISE EXCEPTION 'El aviso ya no procede para el suceso.'
                            USING ERRCODE = '23514', CONSTRAINT = 'CK_PropuestaAvisoSuceso_Vigencia';
                    END IF;
                    RETURN NEW;
                END
                $guardia$;
                REVOKE ALL ON FUNCTION public.app_proteger_propuesta_aviso_suceso() FROM PUBLIC;
                CREATE TRIGGER "TR_PropuestaAvisoSuceso_Vigencia" BEFORE INSERT ON public."PropuestasAvisoSuceso"
                    FOR EACH ROW EXECUTE FUNCTION public.app_proteger_propuesta_aviso_suceso();
                """.ReplaceLineEndings("\n"));
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $aislamiento$
                BEGIN
                    IF current_setting('transaction_isolation') <> 'read committed' THEN
                        RAISE EXCEPTION 'La reversión requiere READ COMMITTED.' USING ERRCODE = '25000';
                    END IF;
                END
                $aislamiento$;
                LOCK TABLE public."SucesosPreventivosCentro" IN ACCESS EXCLUSIVE MODE;
                ALTER TABLE ONLY public."SucesosPreventivosCentro" NO FORCE ROW LEVEL SECURITY;
                LOCK TABLE public."PropuestasAvisoSuceso" IN ACCESS EXCLUSIVE MODE;
                ALTER TABLE ONLY public."PropuestasAvisoSuceso" NO FORCE ROW LEVEL SECURITY;
                DO $migracion$
                BEGIN
                    IF pg_catalog.row_security_active('public."PropuestasAvisoSuceso"'::regclass)
                       OR pg_catalog.row_security_active('public."SucesosPreventivosCentro"'::regclass)
                       OR EXISTS (SELECT 1 FROM public."SucesosPreventivosCentro" WHERE "EmpresasAlParalizar" IS NOT NULL)
                       OR EXISTS (SELECT 1 FROM public."PropuestasAvisoSuceso") THEN
                        RAISE EXCEPTION 'No se pueden descartar las propuestas de aviso.' USING ERRCODE = '23514';
                    END IF;
                END
                $migracion$;
                ALTER TABLE ONLY public."SucesosPreventivosCentro" FORCE ROW LEVEL SECURITY;
                DROP TRIGGER "TR_SucesoPreventivoCentro_Presentes" ON public."SucesosPreventivosCentro";
                DROP FUNCTION public.app_proteger_presentes_paralizacion();
                DROP TRIGGER "TR_PropuestaAvisoSuceso_Vigencia" ON public."PropuestasAvisoSuceso";
                DROP FUNCTION public.app_proteger_propuesta_aviso_suceso();
                """.ReplaceLineEndings("\n"));

            migrationBuilder.DropTable(
                name: "PropuestasAvisoSuceso");

            migrationBuilder.DropColumn(
                name: "EmpresasAlParalizar",
                table: "SucesosPreventivosCentro");
        }
    }
}
