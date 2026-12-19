using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <inheritdoc />
    public partial class PlanificacionTrabajoCentro : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddUniqueConstraint(
                name: "AK_ActividadesContrato_TenantId_Id",
                table: "ActividadesContrato",
                columns: new[] { "TenantId", "Id" });

            migrationBuilder.CreateTable(
                name: "ZonasTrabajoCentro",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CentroId = table.Column<Guid>(type: "uuid", nullable: false),
                    Nombre = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Version = table.Column<Guid>(type: "uuid", nullable: false),
                    RetiradaEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ModificadaPorUsuarioId = table.Column<Guid>(type: "uuid", nullable: false),
                    ModificadaEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ZonasTrabajoCentro", x => x.Id);
                    table.UniqueConstraint("AK_ZonasTrabajoCentro_TenantId_Id_CentroId", x => new { x.TenantId, x.Id, x.CentroId });
                    table.CheckConstraint("CK_ZonaTrabajoCentro_Nombre", "\"Nombre\" = btrim(\"Nombre\") AND length(\"Nombre\") > 0 AND \"Nombre\" !~ '[[:cntrl:]]'");
                    table.ForeignKey(
                        name: "FK_ZonasTrabajoCentro_Centros_TenantId_CentroId",
                        columns: x => new { x.TenantId, x.CentroId },
                        principalTable: "Centros",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "TrabajosProgramadosCentro",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CentroId = table.Column<Guid>(type: "uuid", nullable: false),
                    ZonaId = table.Column<Guid>(type: "uuid", nullable: false),
                    ContratoAccesoId = table.Column<Guid>(type: "uuid", nullable: false),
                    ParticipacionContratoAccesoId = table.Column<Guid>(type: "uuid", nullable: false),
                    EmpresaContratistaId = table.Column<Guid>(type: "uuid", nullable: false),
                    ActividadContratoId = table.Column<Guid>(type: "uuid", nullable: false),
                    ActividadId = table.Column<Guid>(type: "uuid", nullable: false),
                    DesdeUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    HastaUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Version = table.Column<Guid>(type: "uuid", nullable: false),
                    CanceladoEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ModificadoPorUsuarioId = table.Column<Guid>(type: "uuid", nullable: false),
                    ModificadoEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TrabajosProgramadosCentro", x => x.Id);
                    table.CheckConstraint("CK_TrabajoProgramadoCentro_Franja", "\"DesdeUtc\" < \"HastaUtc\" AND \"ModificadoEnUtc\" <= \"DesdeUtc\" AND isfinite(\"HastaUtc\") AND isfinite(\"DesdeUtc\")");
                    table.ForeignKey(
                        name: "FK_TrabajosProgramadosCentro_ActividadesContrato_TenantId_Acti~",
                        columns: x => new { x.TenantId, x.ActividadContratoId },
                        principalTable: "ActividadesContrato",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_TrabajosProgramadosCentro_ParticipacionesContratoAcceso_Ten~",
                        columns: x => new { x.TenantId, x.ParticipacionContratoAccesoId, x.ContratoAccesoId, x.EmpresaContratistaId },
                        principalTable: "ParticipacionesContratoAcceso",
                        principalColumns: new[] { "TenantId", "Id", "ContratoAccesoId", "EmpresaContratistaId" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_TrabajosProgramadosCentro_ZonasTrabajoCentro_TenantId_ZonaI~",
                        columns: x => new { x.TenantId, x.ZonaId, x.CentroId },
                        principalTable: "ZonasTrabajoCentro",
                        principalColumns: new[] { "TenantId", "Id", "CentroId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_TrabajosProgramadosCentro_TenantId_ActividadContratoId",
                table: "TrabajosProgramadosCentro",
                columns: new[] { "TenantId", "ActividadContratoId" });

            migrationBuilder.CreateIndex(
                name: "IX_TrabajosProgramadosCentro_TenantId_CentroId_DesdeUtc_HastaU~",
                table: "TrabajosProgramadosCentro",
                columns: new[] { "TenantId", "CentroId", "DesdeUtc", "HastaUtc" },
                filter: "\"CanceladoEnUtc\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_TrabajosProgramadosCentro_TenantId_ParticipacionContratoAcc~",
                table: "TrabajosProgramadosCentro",
                columns: new[] { "TenantId", "ParticipacionContratoAccesoId", "ContratoAccesoId", "EmpresaContratistaId" });

            migrationBuilder.CreateIndex(
                name: "IX_TrabajosProgramadosCentro_TenantId_ZonaId_CentroId",
                table: "TrabajosProgramadosCentro",
                columns: new[] { "TenantId", "ZonaId", "CentroId" });

            migrationBuilder.CreateIndex(
                name: "UX_TrabajoProgramadoCentro_Franja",
                table: "TrabajosProgramadosCentro",
                columns: new[] { "TenantId", "ZonaId", "ParticipacionContratoAccesoId", "ActividadContratoId", "DesdeUtc", "HastaUtc" },
                unique: true,
                filter: "\"CanceladoEnUtc\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_ZonasTrabajoCentro_TenantId_CentroId",
                table: "ZonasTrabajoCentro",
                columns: new[] { "TenantId", "CentroId" });

            migrationBuilder.Sql("""
                CREATE UNIQUE INDEX "UX_ZonasTrabajoCentro_Nombre" ON public."ZonasTrabajoCentro"
                    ("TenantId", "CentroId", lower("Nombre")) WHERE "RetiradaEnUtc" IS NULL;
                ALTER TABLE public."ZonasTrabajoCentro" ENABLE ROW LEVEL SECURITY;
                ALTER TABLE ONLY public."ZonasTrabajoCentro" FORCE ROW LEVEL SECURITY;
                CREATE POLICY aislamiento_tenant ON public."ZonasTrabajoCentro"
                    USING ("TenantId" = (SELECT public.app_ctx_tenant_id()))
                    WITH CHECK ("TenantId" = (SELECT public.app_ctx_tenant_id())
                        AND "ModificadaPorUsuarioId" = (SELECT public.app_ctx_usuario_id()));
                REVOKE ALL ON TABLE public."ZonasTrabajoCentro" FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
                GRANT SELECT, INSERT, UPDATE ("Nombre", "Version", "RetiradaEnUtc", "ModificadaPorUsuarioId", "ModificadaEnUtc")
                    ON TABLE public."ZonasTrabajoCentro" TO cae_app_runtime;
                ALTER TABLE public."TrabajosProgramadosCentro" ENABLE ROW LEVEL SECURITY;
                ALTER TABLE ONLY public."TrabajosProgramadosCentro" FORCE ROW LEVEL SECURITY;
                CREATE POLICY aislamiento_tenant ON public."TrabajosProgramadosCentro"
                    USING ("TenantId" = (SELECT public.app_ctx_tenant_id()))
                    WITH CHECK ("TenantId" = (SELECT public.app_ctx_tenant_id())
                        AND "ModificadoPorUsuarioId" = (SELECT public.app_ctx_usuario_id()));
                REVOKE ALL ON TABLE public."TrabajosProgramadosCentro" FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
                GRANT SELECT, INSERT, UPDATE ("ZonaId", "DesdeUtc", "HastaUtc", "Version", "CanceladoEnUtc", "ModificadoPorUsuarioId", "ModificadoEnUtc")
                    ON TABLE public."TrabajosProgramadosCentro" TO cae_app_runtime;

                CREATE FUNCTION public.app_proteger_zona_trabajo_centro() RETURNS trigger
                LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp AS $guardia$
                BEGIN
                    IF NOT coalesce(public.app_ctx_valido(), false)
                       OR NOT EXISTS (SELECT 1 FROM public."Centros" c WHERE c."TenantId" = NEW."TenantId"
                                      AND c."Id" = NEW."CentroId" AND NOT c."EstaEliminado")
                       OR (TG_OP = 'INSERT' AND NEW."RetiradaEnUtc" IS NOT NULL)
                       OR (TG_OP = 'UPDATE' AND (OLD."RetiradaEnUtc" IS NOT NULL OR OLD."Version" = NEW."Version"
                           OR NEW."ModificadaEnUtc" < OLD."ModificadaEnUtc"))
                       OR (NEW."RetiradaEnUtc" IS NOT NULL AND (NEW."RetiradaEnUtc" <> NEW."ModificadaEnUtc"
                           OR NEW."Nombre" <> OLD."Nombre" OR EXISTS (
                              SELECT 1 FROM public."TrabajosProgramadosCentro" p
                               WHERE p."TenantId" = NEW."TenantId" AND p."ZonaId" = NEW."Id"
                                 AND p."CanceladoEnUtc" IS NULL AND p."HastaUtc" > statement_timestamp())))
                    THEN
                        RAISE EXCEPTION 'No se puede modificar la zona de trabajo.'
                            USING ERRCODE = '23514', CONSTRAINT = 'CK_ZonaTrabajoCentro_Vigencia';
                    END IF;
                    RETURN NEW;
                END
                $guardia$;

                CREATE FUNCTION public.app_proteger_trabajo_programado_centro() RETURNS trigger
                LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp AS $guardia$
                DECLARE
                    inicio date := (NEW."DesdeUtc" AT TIME ZONE 'Europe/Madrid')::date;
                    fin date := ((NEW."HastaUtc" - interval '1 microsecond') AT TIME ZONE 'Europe/Madrid')::date;
                BEGIN
                    IF NOT coalesce(public.app_ctx_valido(), false)
                       OR NEW."DesdeUtc" <= clock_timestamp()
                       OR (TG_OP = 'INSERT' AND NEW."CanceladoEnUtc" IS NOT NULL)
                       OR (TG_OP = 'UPDATE' AND (OLD."CanceladoEnUtc" IS NOT NULL OR OLD."Version" = NEW."Version"
                           OR NEW."ModificadoEnUtc" < OLD."ModificadoEnUtc" OR OLD."DesdeUtc" <= clock_timestamp()))
                       OR (NEW."CanceladoEnUtc" IS NOT NULL AND (NEW."CanceladoEnUtc" <> NEW."ModificadoEnUtc"
                           OR NEW."ZonaId" <> OLD."ZonaId" OR NEW."DesdeUtc" <> OLD."DesdeUtc" OR NEW."HastaUtc" <> OLD."HastaUtc"))
                    THEN
                        RAISE EXCEPTION 'La franja ya no es modificable.'
                            USING ERRCODE = '23514', CONSTRAINT = 'CK_TrabajoProgramadoCentro_Vigencia';
                    END IF;
                    IF NEW."CanceladoEnUtc" IS NOT NULL THEN
                        RETURN NEW;
                    END IF;
                    IF NOT EXISTS (
                        SELECT 1 FROM public."ZonasTrabajoCentro" z
                          JOIN public."Centros" c ON c."TenantId" = z."TenantId" AND c."Id" = z."CentroId"
                          JOIN public."ContratosAcceso" k ON k."TenantId" = z."TenantId" AND k."CentroId" = z."CentroId"
                          JOIN public."ParticipacionesContratoAcceso" p ON p."TenantId" = k."TenantId" AND p."ContratoAccesoId" = k."Id"
                          JOIN public."ActividadesContrato" a ON a."TenantId" = k."TenantId" AND a."ContratoAccesoId" = k."Id"
                         WHERE z."Id" = NEW."ZonaId" AND z."TenantId" = NEW."TenantId" AND z."CentroId" = NEW."CentroId"
                           AND z."RetiradaEnUtc" IS NULL AND NOT c."EstaEliminado"
                           AND k."Id" = NEW."ContratoAccesoId" AND k."Estado" = 'Activo' AND NOT k."EstaEliminado"
                           AND k."FechaInicio" <= inicio AND (k."FechaFin" IS NULL OR k."FechaFin" >= fin)
                           AND (k."FechaCierreReal" IS NULL OR k."FechaCierreReal" >= fin)
                           AND p."Id" = NEW."ParticipacionContratoAccesoId" AND p."EmpresaContratistaId" = NEW."EmpresaContratistaId"
                           AND NOT p."EstaEliminado" AND p."FechaAlta" <= inicio
                           AND (p."Estado" = 'Activa' OR (p."Estado" = 'Retirada' AND p."FechaRetirada" > fin))
                           AND a."Id" = NEW."ActividadContratoId" AND a."ActividadId" = NEW."ActividadId" AND NOT a."EstaEliminado"
                           AND (a."CerradaEnUtc" IS NULL OR a."VigenteHasta" IS NOT NULL)
                           AND (a."VigenteDesde" IS NULL OR a."VigenteDesde" <= inicio)
                           AND (a."VigenteHasta" IS NULL OR a."VigenteHasta" >= fin)
                         FOR SHARE OF z)
                    THEN
                        RAISE EXCEPTION 'La zona, el contrato, la participación o la actividad no cubren la franja.'
                            USING ERRCODE = '23514', CONSTRAINT = 'CK_TrabajoProgramadoCentro_Vigencia';
                    END IF;
                    IF NEW."DesdeUtc" <= clock_timestamp()
                       OR (TG_OP = 'UPDATE' AND OLD."DesdeUtc" <= clock_timestamp())
                    THEN
                        RAISE EXCEPTION 'La franja ha comenzado durante la espera.'
                            USING ERRCODE = '23514', CONSTRAINT = 'CK_TrabajoProgramadoCentro_Vigencia';
                    END IF;
                    RETURN NEW;
                END
                $guardia$;
                REVOKE ALL ON FUNCTION public.app_proteger_zona_trabajo_centro() FROM PUBLIC;
                REVOKE ALL ON FUNCTION public.app_proteger_trabajo_programado_centro() FROM PUBLIC;
                CREATE TRIGGER "TR_ZonaTrabajoCentro_Vigencia" BEFORE INSERT OR UPDATE ON public."ZonasTrabajoCentro"
                    FOR EACH ROW EXECUTE FUNCTION public.app_proteger_zona_trabajo_centro();
                CREATE TRIGGER "TR_TrabajoProgramadoCentro_Vigencia" BEFORE INSERT OR UPDATE ON public."TrabajosProgramadosCentro"
                    FOR EACH ROW EXECUTE FUNCTION public.app_proteger_trabajo_programado_centro();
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
                LOCK TABLE public."ZonasTrabajoCentro", public."TrabajosProgramadosCentro" IN ACCESS EXCLUSIVE MODE;
                ALTER TABLE ONLY public."ZonasTrabajoCentro" NO FORCE ROW LEVEL SECURITY;
                ALTER TABLE ONLY public."TrabajosProgramadosCentro" NO FORCE ROW LEVEL SECURITY;
                DO $migracion$
                BEGIN
                    IF pg_catalog.row_security_active('public."ZonasTrabajoCentro"'::regclass)
                       OR pg_catalog.row_security_active('public."TrabajosProgramadosCentro"'::regclass)
                       OR EXISTS (SELECT 1 FROM public."ZonasTrabajoCentro")
                       OR EXISTS (SELECT 1 FROM public."TrabajosProgramadosCentro") THEN
                        RAISE EXCEPTION 'No se puede acreditar que la planificación de los Centros esté vacía.';
                    END IF;
                END
                $migracion$;
                DROP TRIGGER "TR_TrabajoProgramadoCentro_Vigencia" ON public."TrabajosProgramadosCentro";
                DROP TRIGGER "TR_ZonaTrabajoCentro_Vigencia" ON public."ZonasTrabajoCentro";
                DROP FUNCTION public.app_proteger_trabajo_programado_centro();
                DROP FUNCTION public.app_proteger_zona_trabajo_centro();
                """.ReplaceLineEndings("\n"));

            migrationBuilder.DropTable(
                name: "TrabajosProgramadosCentro");

            migrationBuilder.DropTable(
                name: "ZonasTrabajoCentro");

            migrationBuilder.DropUniqueConstraint(
                name: "AK_ActividadesContrato_TenantId_Id",
                table: "ActividadesContrato");
        }
    }
}
