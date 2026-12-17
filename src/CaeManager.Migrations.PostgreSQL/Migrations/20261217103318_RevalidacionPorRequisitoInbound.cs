using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <inheritdoc />
    public partial class RevalidacionPorRequisitoInbound : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "RevalidacionesRequisitoInbound",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    RequisitoId = table.Column<Guid>(type: "uuid", nullable: false),
                    RevisionId = table.Column<Guid>(type: "uuid", nullable: false),
                    ParticipacionId = table.Column<Guid>(type: "uuid", nullable: false),
                    ContratoAccesoId = table.Column<Guid>(type: "uuid", nullable: false),
                    EvidenciaId = table.Column<Guid>(type: "uuid", nullable: false),
                    VersionEvidencia = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantOrigenId = table.Column<Guid>(type: "uuid", nullable: false),
                    DocumentoOrigenId = table.Column<Guid>(type: "uuid", nullable: false),
                    TipoDocumentoId = table.Column<Guid>(type: "uuid", nullable: false),
                    HuellaSha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    FechaEmision = table.Column<DateOnly>(type: "date", nullable: false),
                    FechaVencimiento = table.Column<DateOnly>(type: "date", nullable: true),
                    SolicitadaPorUsuarioId = table.Column<Guid>(type: "uuid", nullable: false),
                    SolicitadaEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RevalidacionesRequisitoInbound", x => x.Id);
                    table.UniqueConstraint("AK_RevalidacionesRequisitoInbound_TenantId_Id", x => new { x.TenantId, x.Id });
                    table.CheckConstraint("CK_Revalidacion_Original", "\"TenantOrigenId\" <> \"TenantId\" AND \"HuellaSha256\" ~ '^[0-9a-f]{64}$'\nAND (\"FechaVencimiento\" IS NULL OR \"FechaVencimiento\" >= \"FechaEmision\")\nAND \"RevisionId\" <> '00000000-0000-0000-0000-000000000000'::uuid\nAND \"VersionEvidencia\" <> '00000000-0000-0000-0000-000000000000'::uuid");
                    table.ForeignKey(
                        name: "FK_RevalidacionesRequisitoInbound_EvidenciasInbound_TenantId_C~",
                        columns: x => new { x.TenantId, x.ContratoAccesoId, x.DocumentoOrigenId, x.EvidenciaId },
                        principalTable: "EvidenciasInbound",
                        principalColumns: new[] { "TenantId", "ContratoAccesoId", "DocumentoOrigenId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_RevalidacionesRequisitoInbound_ParticipacionesContratoAcces~",
                        columns: x => new { x.TenantId, x.ContratoAccesoId, x.ParticipacionId },
                        principalTable: "ParticipacionesContratoAcceso",
                        principalColumns: new[] { "TenantId", "ContratoAccesoId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_RevalidacionesRequisitoInbound_RequisitosPlantilla_TenantId~",
                        columns: x => new { x.TenantId, x.RequisitoId },
                        principalTable: "RequisitosPlantilla",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "DecisionesRevalidacionInbound",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    RevalidacionId = table.Column<Guid>(type: "uuid", nullable: false),
                    Tipo = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    CausaRechazo = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: true),
                    MotivoRechazo = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    RegistradoPorUsuarioId = table.Column<Guid>(type: "uuid", nullable: false),
                    RegistradoEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    EfectivoDesdeUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Estado = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    CerradaPorUsuarioId = table.Column<Guid>(type: "uuid", nullable: true),
                    CerradaEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DecisionesRevalidacionInbound", x => x.Id);
                    table.CheckConstraint("CK_DecisionRevalidacion_Rechazo", "(\"Tipo\" = 'Validado' AND \"CausaRechazo\" IS NULL AND \"MotivoRechazo\" IS NULL)\nOR (\"Tipo\" = 'Rechazado' AND \"CausaRechazo\" IS NOT NULL AND \"CausaRechazo\" IN\n    ('Ilegible','DocumentoEquivocado','DatosErroneos','CaducadoAlPresentar','FaltaFirmaOSello','FormatoNoAdmitido','Otro','Incompleto')\n    AND \"MotivoRechazo\" IS NOT NULL AND \"MotivoRechazo\" ~ '[^[:space:]\\u0085\\u00a0\\u1680\\u2000-\\u200a\\u2028\\u2029\\u202f\\u205f\\u3000]')");
                    table.CheckConstraint("CK_DecisionRevalidacion_Ventana", "\"EfectivoDesdeUtc\" = \"RegistradoEnUtc\" + interval '10 seconds' AND (\n    (\"Estado\" = 'EnVentana' AND \"CerradaEnUtc\" IS NULL AND \"CerradaPorUsuarioId\" IS NULL)\n    OR (\"CerradaEnUtc\" IS NOT NULL AND \"CerradaPorUsuarioId\" IS NOT NULL AND (\n        (\"Estado\" = 'Deshecho' AND \"CerradaPorUsuarioId\" = \"RegistradoPorUsuarioId\"\n            AND \"CerradaEnUtc\" BETWEEN \"RegistradoEnUtc\" AND \"EfectivoDesdeUtc\")\n        OR (\"Estado\" IN ('Materializado', 'Descartado') AND \"CerradaEnUtc\" > \"EfectivoDesdeUtc\"))))");
                    table.ForeignKey(
                        name: "FK_DecisionesRevalidacionInbound_RevalidacionesRequisitoInboun~",
                        columns: x => new { x.TenantId, x.RevalidacionId },
                        principalTable: "RevalidacionesRequisitoInbound",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_DecisionRevalidacion_Pendiente",
                table: "DecisionesRevalidacionInbound",
                columns: new[] { "TenantId", "EfectivoDesdeUtc" },
                filter: "\"Estado\" = 'EnVentana'");

            migrationBuilder.CreateIndex(
                name: "IX_DecisionRevalidacion_Unica",
                table: "DecisionesRevalidacionInbound",
                columns: new[] { "TenantId", "RevalidacionId" },
                unique: true,
                filter: "\"Estado\" IN ('EnVentana', 'Materializado')");

            migrationBuilder.CreateIndex(
                name: "IX_Revalidacion_Cobertura",
                table: "RevalidacionesRequisitoInbound",
                columns: new[] { "TenantId", "RequisitoId", "RevisionId", "ParticipacionId", "EvidenciaId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_RevalidacionesRequisitoInbound_TenantId_ContratoAccesoId_Do~",
                table: "RevalidacionesRequisitoInbound",
                columns: new[] { "TenantId", "ContratoAccesoId", "DocumentoOrigenId", "EvidenciaId" });

            migrationBuilder.CreateIndex(
                name: "IX_RevalidacionesRequisitoInbound_TenantId_ContratoAccesoId_Pa~",
                table: "RevalidacionesRequisitoInbound",
                columns: new[] { "TenantId", "ContratoAccesoId", "ParticipacionId" });

            migrationBuilder.Sql("""
                ALTER TABLE public."RevalidacionesRequisitoInbound" ENABLE ROW LEVEL SECURITY;
                ALTER TABLE public."RevalidacionesRequisitoInbound" FORCE ROW LEVEL SECURITY;
                CREATE POLICY aislamiento_tenant ON public."RevalidacionesRequisitoInbound"
                    USING ("TenantId" = (SELECT public.app_ctx_tenant_id()))
                    WITH CHECK ("TenantId" = (SELECT public.app_ctx_tenant_id()));
                REVOKE ALL ON TABLE public."RevalidacionesRequisitoInbound" FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
                GRANT SELECT ON TABLE public."RevalidacionesRequisitoInbound" TO cae_app_runtime;
                ALTER TABLE public."DecisionesRevalidacionInbound" ENABLE ROW LEVEL SECURITY;
                ALTER TABLE public."DecisionesRevalidacionInbound" FORCE ROW LEVEL SECURITY;
                CREATE POLICY aislamiento_tenant ON public."DecisionesRevalidacionInbound"
                    USING ("TenantId" = (SELECT public.app_ctx_tenant_id()))
                    WITH CHECK ("TenantId" = (SELECT public.app_ctx_tenant_id()));
                REVOKE ALL ON TABLE public."DecisionesRevalidacionInbound" FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
                GRANT SELECT ON TABLE public."DecisionesRevalidacionInbound" TO cae_app_runtime;
                CREATE FUNCTION public.app_proteger_revalidacion_inbound() RETURNS trigger
                LANGUAGE plpgsql SECURITY INVOKER SET search_path = pg_catalog, pg_temp AS $guardia$
                DECLARE
                    actor uuid := public.app_ctx_usuario_id();
                    ahora timestamptz;
                    solicitud public."RevalidacionesRequisitoInbound"%ROWTYPE;
                BEGIN
                    IF NOT coalesce(public.app_ctx_valido(), false) OR actor IS NULL OR NEW."TenantId" IS DISTINCT FROM public.app_ctx_tenant_id() THEN
                        RAISE EXCEPTION 'Falta el contexto firmado del Tenant TCE.' USING ERRCODE = '42501';
                    END IF;
                    IF TG_TABLE_NAME = 'RevalidacionesRequisitoInbound' THEN
                        IF NEW."SolicitadaPorUsuarioId" IS DISTINCT FROM actor OR NEW."SolicitadaEnUtc" > clock_timestamp() THEN
                            RAISE EXCEPTION 'La solicitud no corresponde al usuario o al momento de la edición.' USING ERRCODE = '23514';
                        END IF;
                        solicitud := NEW;
                    ELSE
                        IF current_setting('transaction_isolation') <> 'read committed' THEN
                            RAISE EXCEPTION 'La revalidación requiere READ COMMITTED.' USING ERRCODE = '25000';
                        END IF;
                        PERFORM pg_advisory_xact_lock(hashtextextended('revalidacion:' || NEW."TenantId"::text || ':' || NEW."RevalidacionId"::text, 0));
                        SELECT s.* INTO STRICT solicitud FROM public."RevalidacionesRequisitoInbound" s
                         WHERE s."TenantId" = NEW."TenantId" AND s."Id" = NEW."RevalidacionId";
                        ahora := clock_timestamp();
                        IF TG_OP = 'INSERT' THEN
                            IF NEW."RegistradoPorUsuarioId" IS DISTINCT FROM actor OR NEW."Estado" <> 'EnVentana' THEN
                                RAISE EXCEPTION 'El veredicto debe ser actual, propio y estar en ventana.' USING ERRCODE = '23514';
                            END IF;
                        ELSE
                            IF OLD."Estado" <> 'EnVentana' OR NEW."Estado" = 'EnVentana' OR NEW."CerradaPorUsuarioId" IS DISTINCT FROM actor
                                OR NEW."CerradaEnUtc" NOT BETWEEN ahora - interval '5 seconds' AND ahora + interval '5 seconds'
                                OR (NEW."Estado" = 'Deshecho') IS DISTINCT FROM (ahora <= OLD."EfectivoDesdeUtc")
                                OR (to_jsonb(OLD) - 'Estado' - 'CerradaEnUtc' - 'CerradaPorUsuarioId')
                                   IS DISTINCT FROM (to_jsonb(NEW) - 'Estado' - 'CerradaEnUtc' - 'CerradaPorUsuarioId') THEN
                                RAISE EXCEPTION 'El cierre de la decisión es irreversible y respeta la ventana.' USING ERRCODE = '23514', CONSTRAINT = 'TR_DecisionRevalidacion_Cierre';
                            END IF;
                            IF NEW."Estado" IN ('Deshecho', 'Descartado') THEN
                                RETURN NEW;
                            END IF;
                        END IF;
                    END IF;

                    IF NOT EXISTS (
                        SELECT 1 FROM public."EvidenciasInbound" e
                        JOIN public."TiposDocumento" t ON t."TenantId" = e."TenantId" AND t."Id" = e."TipoDocumentoId"
                        JOIN public."ParticipacionesContratoAcceso" p ON p."TenantId" = e."TenantId" AND p."ContratoAccesoId" = e."ContratoAccesoId"
                        WHERE e."TenantId" = solicitud."TenantId" AND e."Id" = solicitud."EvidenciaId" AND e."Version" = solicitud."VersionEvidencia"
                          AND e."ContratoAccesoId" = solicitud."ContratoAccesoId" AND e."TipoDocumentoId" = solicitud."TipoDocumentoId"
                          AND e."TenantOrigenId" = solicitud."TenantOrigenId" AND e."DocumentoOrigenId" = solicitud."DocumentoOrigenId"
                          AND e."HuellaSha256" = solicitud."HuellaSha256" AND e."FechaEmision" = solicitud."FechaEmision"
                          AND e."FechaVencimiento" IS NOT DISTINCT FROM solicitud."FechaVencimiento"
                          AND e."Estado" = 'Aceptada' AND NOT e."EstaEliminado" AND e."ValidadaEnUtc" <= solicitud."SolicitadaEnUtc"
                          AND NOT e."SoloConclusionAptitud" AND NOT t."SoloConclusionAptitud" AND t."Sensibilidad" <> 'CategoriaEspecialSalud'
                          AND p."Id" = solicitud."ParticipacionId" AND p."TenantContratistaId" = e."TenantOrigenId"
                          AND NOT p."EstaEliminado" AND p."Estado" = 'Activa'
                          AND p."FechaAlta" <= (solicitud."SolicitadaEnUtc" AT TIME ZONE 'Europe/Madrid')::date
                          AND (p."CorteRequisitosEnUtc" IS NULL OR e."SubidoEnUtc" > p."CorteRequisitosEnUtc")
                        FOR SHARE OF e, p, t
                    ) THEN
                        RAISE EXCEPTION 'La evidencia o la Participación han cambiado.' USING ERRCODE = '23514', CONSTRAINT = 'TR_Revalidacion_Evidencia';
                    END IF;
                    IF TG_TABLE_NAME = 'DecisionesRevalidacionInbound' AND TG_OP = 'INSERT' THEN
                        NEW."RegistradoEnUtc" := clock_timestamp();
                        NEW."EfectivoDesdeUtc" := NEW."RegistradoEnUtc" + interval '10 seconds';
                        IF NEW."RegistradoEnUtc" < solicitud."SolicitadaEnUtc"
                            OR EXISTS (SELECT 1 FROM public."DecisionesRevalidacionInbound" d
                                        WHERE d."TenantId" = NEW."TenantId" AND d."RevalidacionId" = solicitud."Id"
                                          AND d."CerradaEnUtc" > NEW."RegistradoEnUtc") THEN
                            RAISE EXCEPTION 'La decisión no puede preceder a la solicitud ni al cierre anterior.' USING ERRCODE = '23514';
                        END IF;
                    END IF;
                    RETURN NEW;
                END
                $guardia$;
                REVOKE ALL ON FUNCTION public.app_proteger_revalidacion_inbound() FROM PUBLIC;
                CREATE TRIGGER "TR_Revalidacion_Original" BEFORE INSERT ON public."RevalidacionesRequisitoInbound"
                    FOR EACH ROW EXECUTE FUNCTION public.app_proteger_revalidacion_inbound();
                CREATE TRIGGER "TR_DecisionRevalidacion_Cierre" BEFORE INSERT OR UPDATE ON public."DecisionesRevalidacionInbound"
                    FOR EACH ROW EXECUTE FUNCTION public.app_proteger_revalidacion_inbound();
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
                LOCK TABLE public."RevalidacionesRequisitoInbound", public."DecisionesRevalidacionInbound" IN ACCESS EXCLUSIVE MODE;
                ALTER TABLE ONLY public."RevalidacionesRequisitoInbound" NO FORCE ROW LEVEL SECURITY;
                ALTER TABLE ONLY public."DecisionesRevalidacionInbound" NO FORCE ROW LEVEL SECURITY;
                DO $migracion$
                BEGIN
                    IF pg_catalog.row_security_active('public."RevalidacionesRequisitoInbound"'::regclass)
                       OR pg_catalog.row_security_active('public."DecisionesRevalidacionInbound"'::regclass)
                       OR EXISTS (SELECT 1 FROM public."RevalidacionesRequisitoInbound")
                       OR EXISTS (SELECT 1 FROM public."DecisionesRevalidacionInbound") THEN
                        RAISE EXCEPTION 'No se pueden descartar las revalidaciones ni sus decisiones.' USING ERRCODE = '23514';
                    END IF;
                END
                $migracion$;
                DROP TRIGGER "TR_DecisionRevalidacion_Cierre" ON public."DecisionesRevalidacionInbound";
                DROP TRIGGER "TR_Revalidacion_Original" ON public."RevalidacionesRequisitoInbound";
                DROP FUNCTION public.app_proteger_revalidacion_inbound();
                """.ReplaceLineEndings("\n"));

            migrationBuilder.DropTable(
                name: "DecisionesRevalidacionInbound");

            migrationBuilder.DropTable(
                name: "RevalidacionesRequisitoInbound");
        }
    }
}
