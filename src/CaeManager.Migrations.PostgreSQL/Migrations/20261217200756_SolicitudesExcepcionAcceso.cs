using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <inheritdoc />
    public partial class SolicitudesExcepcionAcceso : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(PropietarioFuncionesInbound.Comprobar);
            migrationBuilder.CreateTable(
                name: "SolicitudesExcepcionAcceso",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CentroId = table.Column<Guid>(type: "uuid", nullable: false),
                    ContratoAccesoId = table.Column<Guid>(type: "uuid", nullable: false),
                    VersionContrato = table.Column<Guid>(type: "uuid", nullable: false),
                    ParticipacionId = table.Column<Guid>(type: "uuid", nullable: false),
                    AsignacionId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantOrigenId = table.Column<Guid>(type: "uuid", nullable: false),
                    TrabajadorOrigenId = table.Column<Guid>(type: "uuid", nullable: false),
                    DesdeUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    HastaUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Motivo = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    SolicitadaPorUsuarioId = table.Column<Guid>(type: "uuid", nullable: false),
                    SolicitadaEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Autorizada = table.Column<bool>(type: "boolean", nullable: true),
                    DecididaPorUsuarioId = table.Column<Guid>(type: "uuid", nullable: true),
                    DecididaEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    MotivoDecision = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    RetiradaPorUsuarioId = table.Column<Guid>(type: "uuid", nullable: true),
                    RetiradaEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    MotivoRetirada = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SolicitudesExcepcionAcceso", x => x.Id);
                    table.CheckConstraint("CK_ExcepcionAcceso_Datos", "\"TenantOrigenId\" <> \"TenantId\" AND \"AsignacionId\" <> '00000000-0000-0000-0000-000000000000'::uuid\nAND isfinite(\"SolicitadaEnUtc\") AND isfinite(\"HastaUtc\")\nAND \"SolicitadaEnUtc\" <= \"DesdeUtc\" AND \"DesdeUtc\" < \"HastaUtc\"\nAND \"Motivo\" ~ '[^[:space:]]' AND \"Motivo\" !~ '[[:cntrl:]]'\nAND (\"Autorizada\" IS NULL) = (\"DecididaPorUsuarioId\" IS NULL)\nAND (\"Autorizada\" IS NULL) = (\"DecididaEnUtc\" IS NULL)\nAND (\"Autorizada\" IS NULL) = (\"MotivoDecision\" IS NULL)\nAND (\"DecididaEnUtc\" IS NULL OR (\"DecididaEnUtc\" >= \"SolicitadaEnUtc\" AND \"DecididaEnUtc\" < \"HastaUtc\"\n    AND \"MotivoDecision\" ~ '[^[:space:]]' AND \"MotivoDecision\" !~ '[[:cntrl:]]'))\nAND (\"RetiradaEnUtc\" IS NULL) = (\"RetiradaPorUsuarioId\" IS NULL)\nAND (\"RetiradaEnUtc\" IS NULL) = (\"MotivoRetirada\" IS NULL)\nAND (\"RetiradaEnUtc\" IS NULL OR (\"Autorizada\" IS NOT FALSE AND \"RetiradaEnUtc\" < \"HastaUtc\"\n    AND \"RetiradaEnUtc\" >= coalesce(\"DecididaEnUtc\", \"SolicitadaEnUtc\")\n    AND \"MotivoRetirada\" ~ '[^[:space:]]' AND \"MotivoRetirada\" !~ '[[:cntrl:]]'))");
                    table.ForeignKey(
                        name: "FK_SolicitudesExcepcionAcceso_ParticipacionesContratoAcceso_Te~",
                        columns: x => new { x.TenantId, x.ContratoAccesoId, x.ParticipacionId },
                        principalTable: "ParticipacionesContratoAcceso",
                        principalColumns: new[] { "TenantId", "ContratoAccesoId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SolicitudesExcepcionAcceso_TenantId_CentroId_HastaUtc",
                table: "SolicitudesExcepcionAcceso",
                columns: new[] { "TenantId", "CentroId", "HastaUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_SolicitudesExcepcionAcceso_TenantId_ContratoAccesoId_Partic~",
                table: "SolicitudesExcepcionAcceso",
                columns: new[] { "TenantId", "ContratoAccesoId", "ParticipacionId" });

            migrationBuilder.CreateIndex(
                name: "UX_ExcepcionAcceso_Franja",
                table: "SolicitudesExcepcionAcceso",
                columns: new[] { "TenantId", "ContratoAccesoId", "AsignacionId", "DesdeUtc", "HastaUtc" },
                unique: true,
                filter: "\"RetiradaEnUtc\" IS NULL AND \"Autorizada\" IS NOT FALSE");

            migrationBuilder.Sql("""
                ALTER TABLE public."SolicitudesExcepcionAcceso" ENABLE ROW LEVEL SECURITY;
                ALTER TABLE public."SolicitudesExcepcionAcceso" FORCE ROW LEVEL SECURITY;
                CREATE POLICY aislamiento_tenant ON public."SolicitudesExcepcionAcceso"
                    USING ("TenantId" = (SELECT public.app_ctx_tenant_id()))
                    WITH CHECK ("TenantId" = (SELECT public.app_ctx_tenant_id()));
                REVOKE ALL ON TABLE public."SolicitudesExcepcionAcceso"
                    FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
                GRANT SELECT, INSERT, UPDATE ("Autorizada", "DecididaEnUtc", "DecididaPorUsuarioId",
                    "MotivoDecision", "RetiradaEnUtc", "RetiradaPorUsuarioId", "MotivoRetirada")
                    ON TABLE public."SolicitudesExcepcionAcceso" TO cae_app_runtime;

                CREATE FUNCTION public.app_proteger_solicitud_excepcion_acceso() RETURNS trigger
                LANGUAGE plpgsql SECURITY INVOKER SET search_path = pg_catalog, pg_temp AS $guardia$
                DECLARE
                    actor uuid := public.app_ctx_usuario_id();
                BEGIN
                    IF NOT coalesce(public.app_ctx_valido(), false) OR actor IS NULL
                       OR NEW."TenantId" IS DISTINCT FROM public.app_ctx_tenant_id() THEN
                        RAISE EXCEPTION 'Falta el contexto firmado del Tenant TCE.' USING ERRCODE = '42501';
                    END IF;
                    IF TG_OP = 'INSERT' THEN
                        IF NEW."SolicitadaPorUsuarioId" IS DISTINCT FROM actor OR NEW."SolicitadaEnUtc" > clock_timestamp()
                           OR NEW."RetiradaEnUtc" IS NOT NULL OR NEW."Autorizada" IS NOT NULL THEN
                            RAISE EXCEPTION 'Revisa la autoría y el estado inicial de la solicitud.'
                                USING ERRCODE = '23514', CONSTRAINT = 'CK_ExcepcionAcceso_Autor';
                        END IF;
                    ELSIF NEW."RetiradaEnUtc" IS NOT NULL THEN
                        IF OLD."RetiradaEnUtc" IS NOT NULL OR OLD."Autorizada" IS FALSE
                           OR NEW."RetiradaPorUsuarioId" IS DISTINCT FROM actor OR NEW."RetiradaEnUtc" > clock_timestamp()
                           OR OLD."HastaUtc" <= clock_timestamp()
                           OR (to_jsonb(OLD) - 'RetiradaEnUtc' - 'RetiradaPorUsuarioId' - 'MotivoRetirada')
                              IS DISTINCT FROM (to_jsonb(NEW) - 'RetiradaEnUtc' - 'RetiradaPorUsuarioId' - 'MotivoRetirada') THEN
                            RAISE EXCEPTION 'Revisa la retirada de la solicitud.'
                                USING ERRCODE = '23514', CONSTRAINT = 'CK_ExcepcionAcceso_Retirada';
                        END IF;
                        RETURN NEW;
                    ELSIF OLD."RetiradaEnUtc" IS NOT NULL OR OLD."Autorizada" IS NOT NULL OR NEW."Autorizada" IS NULL
                       OR NEW."DecididaPorUsuarioId" IS DISTINCT FROM actor OR NEW."DecididaEnUtc" > clock_timestamp()
                       OR (to_jsonb(OLD) - 'Autorizada' - 'DecididaEnUtc' - 'DecididaPorUsuarioId' - 'MotivoDecision')
                          IS DISTINCT FROM (to_jsonb(NEW) - 'Autorizada' - 'DecididaEnUtc' - 'DecididaPorUsuarioId' - 'MotivoDecision') THEN
                        RAISE EXCEPTION 'Revisa la decisión sobre la solicitud.'
                            USING ERRCODE = '23514', CONSTRAINT = 'CK_ExcepcionAcceso_Decision';
                    END IF;

                    IF NOT EXISTS (SELECT 1 FROM public."ContratosAcceso" k
                        JOIN public."Centros" c ON c."TenantId" = k."TenantId" AND c."Id" = k."CentroId"
                        JOIN public."ParticipacionesContratoAcceso" p ON p."TenantId" = k."TenantId" AND p."ContratoAccesoId" = k."Id"
                        CROSS JOIN LATERAL (SELECT (NEW."DesdeUtc" AT TIME ZONE 'Europe/Madrid')::date AS inicio,
                            ((NEW."HastaUtc" - interval '1 microsecond') AT TIME ZONE 'Europe/Madrid')::date AS fin) dias
                        WHERE k."TenantId" = NEW."TenantId" AND k."CentroId" = NEW."CentroId" AND NOT c."EstaEliminado"
                          AND k."Id" = NEW."ContratoAccesoId" AND k."Version" = NEW."VersionContrato"
                          AND k."Estado" = 'Activo' AND NOT k."EstaEliminado"
                          AND k."FechaInicio" <= inicio AND (k."FechaFin" IS NULL OR k."FechaFin" >= fin)
                          AND (k."FechaCierreReal" IS NULL OR k."FechaCierreReal" >= fin)
                          AND p."Id" = NEW."ParticipacionId" AND p."TenantContratistaId" = NEW."TenantOrigenId"
                          AND NOT p."EstaEliminado" AND p."FechaAlta" <= inicio
                          AND (p."Estado" = 'Activa' OR (p."Estado" = 'Retirada' AND p."FechaRetirada" > fin))
                        FOR SHARE OF k, p, c) THEN
                        RAISE EXCEPTION 'El contrato y la Participación deben cubrir la franja.'
                            USING ERRCODE = '23514', CONSTRAINT = 'CK_ExcepcionAcceso_Vinculo';
                    END IF;
                    IF public.app_inbound_tce_trabajador_asignado(NEW."ContratoAccesoId", NEW."TrabajadorOrigenId") IS NOT TRUE
                       OR NOT EXISTS (SELECT 1 FROM public.app_inbound_tce_asignaciones_confirmadas(
                           NEW."TenantOrigenId", NEW."CentroId", NEW."TrabajadorOrigenId") x
                           WHERE x."ContratoAccesoId" = NEW."ContratoAccesoId" AND x."CentroId" = NEW."CentroId"
                             AND x."TrabajadorId" = NEW."TrabajadorOrigenId") THEN
                        RAISE EXCEPTION 'No se acredita la Asignación individual.'
                            USING ERRCODE = '23514', CONSTRAINT = 'CK_ExcepcionAcceso_Asignacion';
                    END IF;
                    IF NEW."HastaUtc" <= clock_timestamp() OR (TG_OP = 'INSERT' AND NEW."DesdeUtc" < clock_timestamp()) THEN
                        RAISE EXCEPTION 'La franja ya no admite esta operación.'
                            USING ERRCODE = '23514', CONSTRAINT = 'CK_ExcepcionAcceso_Franja';
                    END IF;
                    RETURN NEW;
                END
                $guardia$;
                REVOKE ALL ON FUNCTION public.app_proteger_solicitud_excepcion_acceso() FROM PUBLIC;
                CREATE TRIGGER "TR_ExcepcionAcceso_Vigencia" BEFORE INSERT OR UPDATE ON public."SolicitudesExcepcionAcceso"
                    FOR EACH ROW EXECUTE FUNCTION public.app_proteger_solicitud_excepcion_acceso();

                -- La comprobación previa bloquea la Asignación por Trabajador. Aquí se exige la misma alta,
                -- incluso tras retirar y volver a asignar al mismo Trabajador. No se devuelven filas al Tenant TCE.
                CREATE FUNCTION public.app_exigir_asignacion_excepcion_acceso() RETURNS trigger
                LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $asignacion$
                BEGIN
                    IF TG_RELID <> 'public."SolicitudesExcepcionAcceso"'::regclass
                       OR NOT coalesce(public.app_ctx_valido(), false) OR public.app_ctx_usuario_id() IS NULL
                       OR NEW."TenantId" IS DISTINCT FROM public.app_ctx_tenant_id()
                       OR NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles
                           WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                        RAISE EXCEPTION 'No se puede comprobar la Asignación individual.' USING ERRCODE = '42501';
                    END IF;
                    IF pg_catalog.current_setting('transaction_isolation') <> 'read committed' THEN
                        RAISE EXCEPTION 'La comprobación requiere READ COMMITTED.' USING ERRCODE = '25000';
                    END IF;
                    PERFORM 1 FROM public."AsignacionesTrabajadorContratoAcceso" a
                        JOIN public.app_inbound_lectura_del_contrato(NEW."TenantId", NEW."ContratoAccesoId",
                            (clock_timestamp() AT TIME ZONE 'Europe/Madrid')::date) l
                          ON a."TenantId" = l.tenant_contratista AND a."CentroId" = l.centro_id
                        WHERE a."TenantTceId" = NEW."TenantId" AND a."TenantId" = NEW."TenantOrigenId"
                          AND a."Id" = NEW."AsignacionId" AND a."CentroId" = NEW."CentroId"
                          AND a."ContratoAccesoId" = NEW."ContratoAccesoId" AND a."TrabajadorId" = NEW."TrabajadorOrigenId"
                          AND a."Estado" = 'Confirmada' AND a."RetiradaEnUtc" IS NULL FOR SHARE OF a;
                    IF NOT FOUND THEN
                        RAISE EXCEPTION 'No se acredita la Asignación individual.'
                            USING ERRCODE = '23514', CONSTRAINT = 'CK_ExcepcionAcceso_Asignacion';
                    END IF;
                    RETURN NULL;
                END
                $asignacion$;
                REVOKE ALL ON FUNCTION public.app_exigir_asignacion_excepcion_acceso()
                    FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
                CREATE TRIGGER "TR_ExcepcionAcceso_Asignacion" AFTER INSERT OR UPDATE ON public."SolicitudesExcepcionAcceso"
                    FOR EACH ROW WHEN (NEW."RetiradaEnUtc" IS NULL)
                    EXECUTE FUNCTION public.app_exigir_asignacion_excepcion_acceso();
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
                LOCK TABLE public."SolicitudesExcepcionAcceso" IN ACCESS EXCLUSIVE MODE;
                ALTER TABLE public."SolicitudesExcepcionAcceso" NO FORCE ROW LEVEL SECURITY;
                DO $migracion$
                BEGIN
                    IF pg_catalog.row_security_active('public."SolicitudesExcepcionAcceso"'::regclass)
                       OR EXISTS (SELECT 1 FROM public."SolicitudesExcepcionAcceso") THEN
                        RAISE EXCEPTION 'No se puede descartar el historial de solicitudes de excepción.'
                            USING ERRCODE = '23514', CONSTRAINT = 'CK_ExcepcionAcceso_ReversionConHistorial';
                    END IF;
                END
                $migracion$;
                DROP TRIGGER "TR_ExcepcionAcceso_Vigencia" ON public."SolicitudesExcepcionAcceso";
                DROP FUNCTION public.app_proteger_solicitud_excepcion_acceso();
                DROP TRIGGER "TR_ExcepcionAcceso_Asignacion" ON public."SolicitudesExcepcionAcceso";
                DROP FUNCTION public.app_exigir_asignacion_excepcion_acceso();
                """.ReplaceLineEndings("\n"));

            migrationBuilder.DropTable(
                name: "SolicitudesExcepcionAcceso");
        }
    }
}
