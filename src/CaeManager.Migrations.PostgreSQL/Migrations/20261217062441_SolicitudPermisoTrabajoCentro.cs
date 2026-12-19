using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <inheritdoc />
    public partial class SolicitudPermisoTrabajoCentro : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "SolicitudesPermisoTrabajoCentro",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CentroId = table.Column<Guid>(type: "uuid", nullable: false),
                    ZonaId = table.Column<Guid>(type: "uuid", nullable: false),
                    TrabajoId = table.Column<Guid>(type: "uuid", nullable: false),
                    VersionTrabajo = table.Column<Guid>(type: "uuid", nullable: false),
                    ContratoAccesoId = table.Column<Guid>(type: "uuid", nullable: false),
                    ParticipacionId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantOrigenId = table.Column<Guid>(type: "uuid", nullable: false),
                    TrabajadorOrigenId = table.Column<Guid>(type: "uuid", nullable: false),
                    Tipo = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    DesdeUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    HastaUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    SolicitadaPorUsuarioId = table.Column<Guid>(type: "uuid", nullable: false),
                    SolicitadaEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    RetiradaPorUsuarioId = table.Column<Guid>(type: "uuid", nullable: true),
                    RetiradaEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SolicitudesPermisoTrabajoCentro", x => x.Id);
                    table.CheckConstraint("CK_SolicitudPermisoTrabajo_Datos", "\"Tipo\" IN ('EnCaliente', 'EnAltura', 'EspacioConfinado', 'Electrico')\nAND \"TenantOrigenId\" <> \"TenantId\" AND \"TrabajadorOrigenId\" <> '00000000-0000-0000-0000-000000000000'::uuid\nAND isfinite(\"SolicitadaEnUtc\") AND isfinite(\"HastaUtc\")\nAND \"SolicitadaEnUtc\" <= \"DesdeUtc\" AND \"DesdeUtc\" < \"HastaUtc\"\nAND (\"RetiradaEnUtc\" IS NULL) = (\"RetiradaPorUsuarioId\" IS NULL)\nAND (\"RetiradaEnUtc\" IS NULL OR (\"RetiradaEnUtc\" >= \"SolicitadaEnUtc\" AND \"RetiradaEnUtc\" < \"HastaUtc\"))");
                    table.ForeignKey(
                        name: "FK_SolicitudesPermisoTrabajoCentro_TrabajosProgramadosCentro_T~",
                        columns: x => new { x.TenantId, x.TrabajoId, x.CentroId },
                        principalTable: "TrabajosProgramadosCentro",
                        principalColumns: new[] { "TenantId", "Id", "CentroId" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_SolicitudesPermisoTrabajoCentro_ZonasTrabajoCentro_TenantId~",
                        columns: x => new { x.TenantId, x.ZonaId, x.CentroId },
                        principalTable: "ZonasTrabajoCentro",
                        principalColumns: new[] { "TenantId", "Id", "CentroId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SolicitudesPermisoTrabajoCentro_TenantId_CentroId_HastaUtc",
                table: "SolicitudesPermisoTrabajoCentro",
                columns: new[] { "TenantId", "CentroId", "HastaUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_SolicitudesPermisoTrabajoCentro_TenantId_TrabajoId_CentroId",
                table: "SolicitudesPermisoTrabajoCentro",
                columns: new[] { "TenantId", "TrabajoId", "CentroId" });

            migrationBuilder.CreateIndex(
                name: "IX_SolicitudesPermisoTrabajoCentro_TenantId_ZonaId_CentroId",
                table: "SolicitudesPermisoTrabajoCentro",
                columns: new[] { "TenantId", "ZonaId", "CentroId" });

            migrationBuilder.CreateIndex(
                name: "UX_SolicitudPermisoTrabajo_Activa",
                table: "SolicitudesPermisoTrabajoCentro",
                columns: new[] { "TenantId", "TrabajoId", "VersionTrabajo", "TenantOrigenId", "TrabajadorOrigenId", "Tipo", "DesdeUtc", "HastaUtc" },
                unique: true,
                filter: "\"RetiradaEnUtc\" IS NULL");

            migrationBuilder.Sql("""
                ALTER TABLE public."SolicitudesPermisoTrabajoCentro" ENABLE ROW LEVEL SECURITY;
                ALTER TABLE ONLY public."SolicitudesPermisoTrabajoCentro" FORCE ROW LEVEL SECURITY;
                CREATE POLICY aislamiento_tenant ON public."SolicitudesPermisoTrabajoCentro"
                    USING ("TenantId" = (SELECT public.app_ctx_tenant_id()))
                    WITH CHECK ("TenantId" = (SELECT public.app_ctx_tenant_id()));
                REVOKE ALL ON TABLE public."SolicitudesPermisoTrabajoCentro"
                    FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
                GRANT SELECT, INSERT, UPDATE ("RetiradaEnUtc", "RetiradaPorUsuarioId")
                    ON TABLE public."SolicitudesPermisoTrabajoCentro" TO cae_app_runtime;
                CREATE FUNCTION public.app_proteger_solicitud_permiso_trabajo() RETURNS trigger
                LANGUAGE plpgsql SECURITY INVOKER SET search_path = pg_catalog, pg_temp AS $guardia$
                DECLARE
                    actor uuid := public.app_ctx_usuario_id();
                BEGIN
                    IF NOT coalesce(public.app_ctx_valido(), false) OR actor IS NULL OR NEW."TenantId" IS DISTINCT FROM public.app_ctx_tenant_id() THEN
                        RAISE EXCEPTION 'Falta el contexto firmado del Tenant TCE.' USING ERRCODE = '42501';
                    END IF;
                    IF TG_OP = 'UPDATE' THEN
                        IF OLD."RetiradaEnUtc" IS NOT NULL OR NEW."RetiradaPorUsuarioId" IS DISTINCT FROM actor
                           OR NEW."RetiradaEnUtc" IS NULL OR NEW."RetiradaEnUtc" > clock_timestamp()
                           OR OLD."HastaUtc" <= clock_timestamp()
                           OR (to_jsonb(OLD) - 'RetiradaEnUtc' - 'RetiradaPorUsuarioId')
                              IS DISTINCT FROM (to_jsonb(NEW) - 'RetiradaEnUtc' - 'RetiradaPorUsuarioId') THEN
                            RAISE EXCEPTION 'La solicitud no admite esta retirada.'
                                USING ERRCODE = '23514', CONSTRAINT = 'CK_SolicitudPermisoTrabajo_Retirada';
                        END IF;
                        RETURN NEW;
                    END IF;
                    IF NEW."SolicitadaPorUsuarioId" IS DISTINCT FROM actor OR NEW."RetiradaEnUtc" IS NOT NULL
                       OR NEW."SolicitadaEnUtc" > clock_timestamp() THEN
                        RAISE EXCEPTION 'Revisa la autoría y la hora de la solicitud.'
                            USING ERRCODE = '23514', CONSTRAINT = 'CK_SolicitudPermisoTrabajo_Autor';
                    END IF;
                    IF NOT EXISTS (SELECT 1 FROM public."TrabajosProgramadosCentro" t
                          JOIN public."ZonasTrabajoCentro" z ON z."TenantId" = t."TenantId" AND z."Id" = t."ZonaId"
                          JOIN public."Centros" c ON c."TenantId" = t."TenantId" AND c."Id" = t."CentroId"
                          JOIN public."ContratosAcceso" k ON k."TenantId" = t."TenantId" AND k."CentroId" = t."CentroId"
                          JOIN public."ParticipacionesContratoAcceso" p ON p."TenantId" = k."TenantId" AND p."ContratoAccesoId" = k."Id"
                          JOIN public."ActividadesContrato" a ON a."TenantId" = k."TenantId" AND a."ContratoAccesoId" = k."Id"
                         CROSS JOIN LATERAL (SELECT (t."DesdeUtc" AT TIME ZONE 'Europe/Madrid')::date AS inicio,
                              ((t."HastaUtc" - interval '1 microsecond') AT TIME ZONE 'Europe/Madrid')::date AS fin) dias
                         WHERE t."TenantId" = NEW."TenantId" AND t."CentroId" = NEW."CentroId"
                           AND t."Id" = NEW."TrabajoId" AND t."Version" = NEW."VersionTrabajo"
                           AND t."CanceladoEnUtc" IS NULL AND t."ZonaId" = NEW."ZonaId"
                           AND t."DesdeUtc" <= NEW."DesdeUtc" AND t."HastaUtc" >= NEW."HastaUtc"
                           AND t."ModificadoEnUtc" <= NEW."SolicitadaEnUtc"
                           AND t."ContratoAccesoId" = NEW."ContratoAccesoId"
                           AND p."Id" = NEW."ParticipacionId" AND p."TenantContratistaId" = NEW."TenantOrigenId"
                           AND z."RetiradaEnUtc" IS NULL AND NOT c."EstaEliminado"
                           AND k."Id" = t."ContratoAccesoId" AND k."Estado" = 'Activo' AND NOT k."EstaEliminado"
                           AND k."FechaInicio" <= inicio AND (k."FechaFin" IS NULL OR k."FechaFin" >= fin)
                           AND (k."FechaCierreReal" IS NULL OR k."FechaCierreReal" >= fin)
                           AND p."Id" = t."ParticipacionContratoAccesoId" AND p."EmpresaContratistaId" = t."EmpresaContratistaId"
                           AND NOT p."EstaEliminado" AND p."FechaAlta" <= inicio
                           AND (p."Estado" = 'Activa' OR (p."Estado" = 'Retirada' AND p."FechaRetirada" > fin))
                           AND a."Id" = t."ActividadContratoId" AND a."ActividadId" = t."ActividadId" AND NOT a."EstaEliminado"
                           AND (a."CerradaEnUtc" IS NULL OR a."VigenteHasta" IS NOT NULL)
                           AND (a."VigenteDesde" IS NULL OR a."VigenteDesde" <= inicio)
                           AND (a."VigenteHasta" IS NULL OR a."VigenteHasta" >= fin)
                         FOR SHARE OF t, z, k, p, a)
                    THEN
                        RAISE EXCEPTION 'El trabajo no cubre la solicitud.'
                            USING ERRCODE = '23514', CONSTRAINT = 'CK_SolicitudPermisoTrabajo_Vigencia';
                    END IF;
                    -- Puede esperar una retirada. La confirmación se lee después con una instantánea nueva.
                    IF public.app_inbound_tce_trabajador_asignado(NEW."ContratoAccesoId", NEW."TrabajadorOrigenId") IS NOT TRUE THEN
                        RAISE EXCEPTION 'No se acredita la Asignación individual.'
                            USING ERRCODE = '23514', CONSTRAINT = 'CK_SolicitudPermisoTrabajo_Asignacion';
                    END IF;
                    IF NOT EXISTS (SELECT 1 FROM public.app_inbound_tce_asignaciones_confirmadas(
                        NEW."TenantOrigenId", NEW."CentroId", NEW."TrabajadorOrigenId") x
                        WHERE x."ContratoAccesoId" = NEW."ContratoAccesoId" AND x."CentroId" = NEW."CentroId"
                          AND x."TrabajadorId" = NEW."TrabajadorOrigenId") THEN
                        RAISE EXCEPTION 'No se acredita la Asignación individual.'
                            USING ERRCODE = '23514', CONSTRAINT = 'CK_SolicitudPermisoTrabajo_Asignacion';
                    END IF;
                    IF NEW."DesdeUtc" < clock_timestamp() THEN
                        RAISE EXCEPTION 'La franja ya empezó.'
                            USING ERRCODE = '23514', CONSTRAINT = 'CK_SolicitudPermisoTrabajo_Vigencia';
                    END IF;
                    RETURN NEW;
                END
                $guardia$;
                REVOKE ALL ON FUNCTION public.app_proteger_solicitud_permiso_trabajo() FROM PUBLIC;
                CREATE TRIGGER "TR_SolicitudPermisoTrabajo_Vigencia" BEFORE INSERT OR UPDATE ON public."SolicitudesPermisoTrabajoCentro"
                    FOR EACH ROW EXECUTE FUNCTION public.app_proteger_solicitud_permiso_trabajo();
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
                LOCK TABLE public."SolicitudesPermisoTrabajoCentro" IN ACCESS EXCLUSIVE MODE;
                ALTER TABLE ONLY public."SolicitudesPermisoTrabajoCentro" NO FORCE ROW LEVEL SECURITY;
                DO $migracion$
                BEGIN
                    IF pg_catalog.row_security_active('public."SolicitudesPermisoTrabajoCentro"'::regclass)
                       OR EXISTS (SELECT 1 FROM public."SolicitudesPermisoTrabajoCentro") THEN
                        RAISE EXCEPTION 'No se pueden descartar las solicitudes de permiso de trabajo.' USING ERRCODE = '23514';
                    END IF;
                END
                $migracion$;
                DROP TRIGGER "TR_SolicitudPermisoTrabajo_Vigencia" ON public."SolicitudesPermisoTrabajoCentro";
                DROP FUNCTION public.app_proteger_solicitud_permiso_trabajo();
                """.ReplaceLineEndings("\n"));

            migrationBuilder.DropTable(
                name: "SolicitudesPermisoTrabajoCentro");
        }
    }
}
