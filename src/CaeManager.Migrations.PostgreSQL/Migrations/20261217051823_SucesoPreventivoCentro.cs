using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <inheritdoc />
    public partial class SucesoPreventivoCentro : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "SucesosPreventivosCentro",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CentroId = table.Column<Guid>(type: "uuid", nullable: false),
                    ZonaId = table.Column<Guid>(type: "uuid", nullable: false),
                    Tipo = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    OcurridoEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    RegistradoEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    RegistradoPorUsuarioId = table.Column<Guid>(type: "uuid", nullable: false),
                    EmpresasPresentesCentro = table.Column<Guid[]>(type: "uuid[]", nullable: false),
                    Descripcion = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    ParalizadaEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ParalizadaPorUsuarioId = table.Column<Guid>(type: "uuid", nullable: true),
                    CerradoEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CerradoPorUsuarioId = table.Column<Guid>(type: "uuid", nullable: true),
                    Version = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SucesosPreventivosCentro", x => x.Id);
                    table.UniqueConstraint("AK_SucesosPreventivosCentro_TenantId_Id", x => new { x.TenantId, x.Id });
                    table.CheckConstraint("CK_SucesoPreventivoCentro_Estado", "\"Tipo\" IN ('Accidente', 'Incidente', 'Paralizacion')\nAND (\"Tipo\" <> 'Paralizacion' OR \"ParalizadaEnUtc\" IS NOT NULL)\nAND isfinite(\"OcurridoEnUtc\") AND isfinite(\"RegistradoEnUtc\") AND \"OcurridoEnUtc\" <= \"RegistradoEnUtc\"\nAND (\"ParalizadaPorUsuarioId\" IS NULL) = (\"ParalizadaEnUtc\" IS NULL)\nAND (\"CerradoPorUsuarioId\" IS NULL) = (\"CerradoEnUtc\" IS NULL)\nAND (\"ParalizadaEnUtc\" IS NULL OR (isfinite(\"ParalizadaEnUtc\") AND \"ParalizadaEnUtc\" >= \"RegistradoEnUtc\"))\nAND (\"CerradoEnUtc\" IS NULL OR (isfinite(\"CerradoEnUtc\") AND \"CerradoEnUtc\" >= coalesce(\"ParalizadaEnUtc\", \"RegistradoEnUtc\")))\nAND length(btrim(\"Descripcion\")) > 0 AND \"Descripcion\" !~ '[[:cntrl:]]'\nAND array_position(\"EmpresasPresentesCentro\", NULL) IS NULL");
                    table.ForeignKey(
                        name: "FK_SucesosPreventivosCentro_ZonasTrabajoCentro_TenantId_ZonaId~",
                        columns: x => new { x.TenantId, x.ZonaId, x.CentroId },
                        principalTable: "ZonasTrabajoCentro",
                        principalColumns: new[] { "TenantId", "Id", "CentroId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "MedidasCorrectorasCentro",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    SucesoId = table.Column<Guid>(type: "uuid", nullable: false),
                    Medida = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    CreadaPorUsuarioId = table.Column<Guid>(type: "uuid", nullable: false),
                    CreadaEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Evidencia = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    ResueltaPorUsuarioId = table.Column<Guid>(type: "uuid", nullable: true),
                    ResueltaEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MedidasCorrectorasCentro", x => x.Id);
                    table.CheckConstraint("CK_MedidaCorrectoraCentro_Estado", "isfinite(\"CreadaEnUtc\") AND length(btrim(\"Medida\")) > 0 AND \"Medida\" !~ '[[:cntrl:]]'\nAND (\"ResueltaPorUsuarioId\" IS NULL) = (\"ResueltaEnUtc\" IS NULL)\nAND (\"Evidencia\" IS NULL) = (\"ResueltaEnUtc\" IS NULL)\nAND (\"ResueltaEnUtc\" IS NULL OR (isfinite(\"ResueltaEnUtc\") AND \"ResueltaEnUtc\" >= \"CreadaEnUtc\"\n    AND length(btrim(\"Evidencia\")) > 0 AND \"Evidencia\" !~ '[[:cntrl:]]'))");
                    table.ForeignKey(
                        name: "FK_MedidasCorrectorasCentro_SucesosPreventivosCentro_TenantId_~",
                        columns: x => new { x.TenantId, x.SucesoId },
                        principalTable: "SucesosPreventivosCentro",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_MedidasCorrectorasCentro_TenantId_SucesoId",
                table: "MedidasCorrectorasCentro",
                columns: new[] { "TenantId", "SucesoId" });

            migrationBuilder.CreateIndex(
                name: "IX_SucesosPreventivosCentro_TenantId_CentroId_OcurridoEnUtc_Id",
                table: "SucesosPreventivosCentro",
                columns: new[] { "TenantId", "CentroId", "OcurridoEnUtc", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_SucesosPreventivosCentro_TenantId_ZonaId",
                table: "SucesosPreventivosCentro",
                columns: new[] { "TenantId", "ZonaId" },
                filter: "\"ParalizadaEnUtc\" IS NOT NULL AND \"CerradoEnUtc\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_SucesosPreventivosCentro_TenantId_ZonaId_CentroId",
                table: "SucesosPreventivosCentro",
                columns: new[] { "TenantId", "ZonaId", "CentroId" });

            migrationBuilder.Sql("""
                ALTER TABLE public."SucesosPreventivosCentro" ENABLE ROW LEVEL SECURITY;
                ALTER TABLE ONLY public."SucesosPreventivosCentro" FORCE ROW LEVEL SECURITY;
                CREATE POLICY aislamiento_tenant ON public."SucesosPreventivosCentro"
                    USING ("TenantId" = (SELECT public.app_ctx_tenant_id()))
                    WITH CHECK ("TenantId" = (SELECT public.app_ctx_tenant_id()));
                ALTER TABLE public."MedidasCorrectorasCentro" ENABLE ROW LEVEL SECURITY;
                ALTER TABLE ONLY public."MedidasCorrectorasCentro" FORCE ROW LEVEL SECURITY;
                CREATE POLICY aislamiento_tenant ON public."MedidasCorrectorasCentro"
                    USING ("TenantId" = (SELECT public.app_ctx_tenant_id()))
                    WITH CHECK ("TenantId" = (SELECT public.app_ctx_tenant_id()));
                REVOKE ALL ON TABLE public."SucesosPreventivosCentro", public."MedidasCorrectorasCentro"
                    FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
                GRANT SELECT, INSERT, UPDATE ("Version", "ParalizadaEnUtc", "ParalizadaPorUsuarioId", "CerradoEnUtc", "CerradoPorUsuarioId")
                    ON TABLE public."SucesosPreventivosCentro" TO cae_app_runtime;
                GRANT SELECT, INSERT, UPDATE ("Evidencia", "ResueltaEnUtc", "ResueltaPorUsuarioId")
                    ON TABLE public."MedidasCorrectorasCentro" TO cae_app_runtime;

                CREATE FUNCTION public.app_proteger_suceso_preventivo_centro() RETURNS trigger
                LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp AS $guardia$
                DECLARE
                    actor uuid := public.app_ctx_usuario_id();
                    presentes uuid[];
                BEGIN
                    IF NOT coalesce(public.app_ctx_valido(), false) OR actor IS NULL OR NEW."TenantId" IS DISTINCT FROM public.app_ctx_tenant_id() THEN
                        RAISE EXCEPTION 'Falta el contexto de registro.' USING ERRCODE = '42501';
                    END IF;
                    IF current_setting('transaction_isolation') <> 'read committed'
                       OR greatest(NEW."RegistradoEnUtc", NEW."ParalizadaEnUtc", NEW."CerradoEnUtc") > clock_timestamp()
                    THEN
                        RAISE EXCEPTION 'El aislamiento o la hora del suceso no son válidos.'
                            USING ERRCODE = '23514', CONSTRAINT = 'CK_SucesoPreventivoCentro_Vigencia';
                    END IF;
                    IF TG_OP = 'INSERT' THEN
                        IF NEW."RegistradoPorUsuarioId" <> actor OR NEW."CerradoEnUtc" IS NOT NULL
                           OR NEW."OcurridoEnUtc" > clock_timestamp()
                           OR (NEW."Tipo" = 'Paralizacion' AND (NEW."ParalizadaPorUsuarioId" IS DISTINCT FROM actor
                               OR NEW."ParalizadaEnUtc" IS DISTINCT FROM NEW."RegistradoEnUtc"))
                           OR (NEW."Tipo" <> 'Paralizacion' AND NEW."ParalizadaEnUtc" IS NOT NULL)
                           OR NOT EXISTS (SELECT 1 FROM public."ZonasTrabajoCentro" z
                               JOIN public."Centros" c ON c."TenantId" = z."TenantId" AND c."Id" = z."CentroId"
                              WHERE z."Id" = NEW."ZonaId" AND z."TenantId" = NEW."TenantId" AND z."CentroId" = NEW."CentroId"
                                AND z."RetiradaEnUtc" IS NULL AND NOT c."EstaEliminado" FOR SHARE OF z)
                        THEN
                            RAISE EXCEPTION 'Registro de suceso no válido.'
                                USING ERRCODE = '23514', CONSTRAINT = 'CK_SucesoPreventivoCentro_Vigencia';
                        END IF;
                        SELECT ARRAY(SELECT DISTINCT x."EmpresaContratistaId" FROM (
                            SELECT DISTINCT ON (r."TenantOrigenId", r."TrabajadorOrigenId") r."EmpresaContratistaId", r."Tipo"
                              FROM public."RegistrosAcceso" r
                             WHERE r."TenantId" = NEW."TenantId" AND r."CentroId" = NEW."CentroId" AND r."OcurridoEnUtc" <= NEW."OcurridoEnUtc"
                             ORDER BY r."TenantOrigenId", r."TrabajadorOrigenId", r."OcurridoEnUtc" DESC,
                                      r."HoraCorregida" DESC, r."RegistradoEnUtc" DESC, r."Id" DESC
                        ) x WHERE x."Tipo" = 'Entrada' ORDER BY x."EmpresaContratistaId") INTO presentes;
                        IF NEW."EmpresasPresentesCentro" IS DISTINCT FROM presentes THEN
                            RAISE EXCEPTION 'Las presencias del Centro han cambiado.'
                                USING ERRCODE = '23514', CONSTRAINT = 'CK_SucesoPreventivoCentro_Presencias';
                        END IF;
                    ELSE
                        IF OLD."CerradoEnUtc" IS NOT NULL OR OLD."Version" = NEW."Version"
                           OR (OLD."ParalizadaEnUtc" IS NOT NULL AND (NEW."ParalizadaEnUtc" IS DISTINCT FROM OLD."ParalizadaEnUtc"
                               OR NEW."ParalizadaPorUsuarioId" IS DISTINCT FROM OLD."ParalizadaPorUsuarioId"))
                           OR (OLD."ParalizadaEnUtc" IS NULL AND NEW."ParalizadaEnUtc" IS NOT NULL
                               AND (NEW."ParalizadaPorUsuarioId" IS DISTINCT FROM actor OR NEW."CerradoEnUtc" IS NOT NULL
                                   OR EXISTS (SELECT 1 FROM public."MedidasCorrectorasCentro" m
                                               WHERE m."TenantId" = NEW."TenantId" AND m."SucesoId" = NEW."Id"
                                                 AND coalesce(m."ResueltaEnUtc", m."CreadaEnUtc") > NEW."ParalizadaEnUtc")))
                           OR (NEW."CerradoEnUtc" IS NOT NULL AND (NEW."CerradoPorUsuarioId" IS DISTINCT FROM actor
                               OR NOT EXISTS (SELECT 1 FROM public."MedidasCorrectorasCentro" m
                                               WHERE m."TenantId" = NEW."TenantId" AND m."SucesoId" = NEW."Id")
                               OR EXISTS (SELECT 1 FROM public."MedidasCorrectorasCentro" m
                                           WHERE m."TenantId" = NEW."TenantId" AND m."SucesoId" = NEW."Id"
                                             AND (m."ResueltaEnUtc" IS NULL OR m."ResueltaEnUtc" > NEW."CerradoEnUtc"))))
                        THEN
                            RAISE EXCEPTION 'El suceso o sus medidas han cambiado.'
                                USING ERRCODE = '23514', CONSTRAINT = 'CK_SucesoPreventivoCentro_Vigencia';
                        END IF;
                    END IF;
                    RETURN NEW;
                END
                $guardia$;
                CREATE FUNCTION public.app_proteger_medida_correctora_centro() RETURNS trigger
                LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp AS $guardia$
                DECLARE
                    actor uuid := public.app_ctx_usuario_id();
                    instante timestamptz := coalesce(NEW."ResueltaEnUtc", NEW."CreadaEnUtc");
                BEGIN
                    IF NOT coalesce(public.app_ctx_valido(), false) OR actor IS NULL OR NEW."TenantId" IS DISTINCT FROM public.app_ctx_tenant_id() THEN
                        RAISE EXCEPTION 'Falta el contexto de la medida.' USING ERRCODE = '42501';
                    END IF;
                    IF current_setting('transaction_isolation') <> 'read committed' OR instante > clock_timestamp()
                       OR (TG_OP = 'INSERT' AND (NEW."CreadaPorUsuarioId" <> actor OR NEW."ResueltaEnUtc" IS NOT NULL))
                       OR (TG_OP = 'UPDATE' AND (OLD."ResueltaEnUtc" IS NOT NULL OR NEW."ResueltaPorUsuarioId" IS DISTINCT FROM actor
                           OR NEW."ResueltaEnUtc" IS NULL))
                       OR NOT EXISTS (SELECT 1 FROM public."SucesosPreventivosCentro" s
                                     WHERE s."TenantId" = NEW."TenantId" AND s."Id" = NEW."SucesoId"
                                       AND s."CerradoEnUtc" IS NULL AND s."RegistradoEnUtc" <= NEW."CreadaEnUtc"
                                       AND coalesce(s."ParalizadaEnUtc", s."RegistradoEnUtc") <= instante FOR UPDATE)
                    THEN
                        RAISE EXCEPTION 'La medida ya no admite cambios.'
                            USING ERRCODE = '23514', CONSTRAINT = 'CK_MedidaCorrectoraCentro_Vigencia';
                    END IF;
                    IF EXISTS (SELECT 1 FROM public."MedidasCorrectorasCentro" m
                                WHERE m."TenantId" = NEW."TenantId" AND m."SucesoId" = NEW."SucesoId"
                                  AND coalesce(m."ResueltaEnUtc", m."CreadaEnUtc") > instante)
                    THEN
                        RAISE EXCEPTION 'La fecha es anterior a la última actuación.'
                            USING ERRCODE = '23514', CONSTRAINT = 'CK_MedidaCorrectoraCentro_Vigencia';
                    END IF;
                    RETURN NEW;
                END
                $guardia$;

                CREATE FUNCTION public.app_comprobar_sucesos_al_retirar_zona() RETURNS trigger
                LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp AS $guardia$
                BEGIN
                    IF NEW."RetiradaEnUtc" IS NOT NULL AND (current_setting('transaction_isolation') <> 'read committed' OR EXISTS (
                        SELECT 1 FROM public."SucesosPreventivosCentro" s
                         WHERE s."TenantId" = NEW."TenantId" AND s."ZonaId" = NEW."Id" AND s."CerradoEnUtc" IS NULL))
                    THEN
                        RAISE EXCEPTION 'Quedan sucesos abiertos en esta zona.'
                            USING ERRCODE = '23514', CONSTRAINT = 'CK_ZonaTrabajoCentro_Vigencia';
                    END IF;
                    RETURN NEW;
                END
                $guardia$;
                REVOKE ALL ON FUNCTION public.app_proteger_suceso_preventivo_centro() FROM PUBLIC;
                REVOKE ALL ON FUNCTION public.app_proteger_medida_correctora_centro() FROM PUBLIC;
                REVOKE ALL ON FUNCTION public.app_comprobar_sucesos_al_retirar_zona() FROM PUBLIC;
                CREATE TRIGGER "TR_SucesoPreventivoCentro_Vigencia" BEFORE INSERT OR UPDATE ON public."SucesosPreventivosCentro"
                    FOR EACH ROW EXECUTE FUNCTION public.app_proteger_suceso_preventivo_centro();
                CREATE TRIGGER "TR_MedidaCorrectoraCentro_Vigencia" BEFORE INSERT OR UPDATE ON public."MedidasCorrectorasCentro"
                    FOR EACH ROW EXECUTE FUNCTION public.app_proteger_medida_correctora_centro();
                CREATE TRIGGER "TR_ZonaTrabajoCentro_Sucesos" BEFORE UPDATE OF "RetiradaEnUtc" ON public."ZonasTrabajoCentro"
                    FOR EACH ROW EXECUTE FUNCTION public.app_comprobar_sucesos_al_retirar_zona();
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
                LOCK TABLE public."SucesosPreventivosCentro", public."MedidasCorrectorasCentro" IN ACCESS EXCLUSIVE MODE;
                ALTER TABLE ONLY public."SucesosPreventivosCentro" NO FORCE ROW LEVEL SECURITY;
                ALTER TABLE ONLY public."MedidasCorrectorasCentro" NO FORCE ROW LEVEL SECURITY;
                DO $migracion$
                BEGIN
                    IF pg_catalog.row_security_active('public."SucesosPreventivosCentro"'::regclass)
                       OR pg_catalog.row_security_active('public."MedidasCorrectorasCentro"'::regclass)
                       OR EXISTS (SELECT 1 FROM public."SucesosPreventivosCentro")
                       OR EXISTS (SELECT 1 FROM public."MedidasCorrectorasCentro") THEN
                        RAISE EXCEPTION 'No se puede acreditar que no existan sucesos preventivos ni medidas correctoras.';
                    END IF;
                END
                $migracion$;
                DROP TRIGGER "TR_ZonaTrabajoCentro_Sucesos" ON public."ZonasTrabajoCentro";
                DROP TRIGGER "TR_MedidaCorrectoraCentro_Vigencia" ON public."MedidasCorrectorasCentro";
                DROP TRIGGER "TR_SucesoPreventivoCentro_Vigencia" ON public."SucesosPreventivosCentro";
                DROP FUNCTION public.app_comprobar_sucesos_al_retirar_zona();
                DROP FUNCTION public.app_proteger_medida_correctora_centro();
                DROP FUNCTION public.app_proteger_suceso_preventivo_centro();
                """.ReplaceLineEndings("\n"));

            migrationBuilder.DropTable(
                name: "MedidasCorrectorasCentro");

            migrationBuilder.DropTable(
                name: "SucesosPreventivosCentro");
        }
    }
}
