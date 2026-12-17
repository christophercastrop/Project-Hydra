using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <inheritdoc />
    public partial class MedidaConcurrenciaCentro : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddUniqueConstraint(
                name: "AK_TrabajosProgramadosCentro_TenantId_Id_CentroId",
                table: "TrabajosProgramadosCentro",
                columns: new[] { "TenantId", "Id", "CentroId" });

            migrationBuilder.AddUniqueConstraint(
                name: "AK_MatricesConcurrenciaCentro_TenantId_Id_CentroId",
                table: "MatricesConcurrenciaCentro",
                columns: new[] { "TenantId", "Id", "CentroId" });

            migrationBuilder.CreateTable(
                name: "MedidasConcurrenciaCentro",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CentroId = table.Column<Guid>(type: "uuid", nullable: false),
                    ZonaId = table.Column<Guid>(type: "uuid", nullable: false),
                    MatrizId = table.Column<Guid>(type: "uuid", nullable: false),
                    PrimerTrabajoId = table.Column<Guid>(type: "uuid", nullable: false),
                    PrimeraVersion = table.Column<Guid>(type: "uuid", nullable: false),
                    SegundoTrabajoId = table.Column<Guid>(type: "uuid", nullable: false),
                    SegundaVersion = table.Column<Guid>(type: "uuid", nullable: false),
                    DesdeUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    HastaUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Medida = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    AcordadaPorUsuarioId = table.Column<Guid>(type: "uuid", nullable: false),
                    AcordadaEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MedidasConcurrenciaCentro", x => x.Id);
                    table.CheckConstraint("CK_MedidaConcurrenciaCentro_Datos", "\"PrimerTrabajoId\" < \"SegundoTrabajoId\" AND \"DesdeUtc\" < \"HastaUtc\"\nAND isfinite(\"AcordadaEnUtc\") AND \"AcordadaEnUtc\" < \"HastaUtc\"\nAND length(btrim(\"Medida\")) > 0 AND \"Medida\" !~ '[[:cntrl:]]'");
                    table.ForeignKey(
                        name: "FK_MedidasConcurrenciaCentro_MatricesConcurrenciaCentro_Tenant~",
                        columns: x => new { x.TenantId, x.MatrizId, x.CentroId },
                        principalTable: "MatricesConcurrenciaCentro",
                        principalColumns: new[] { "TenantId", "Id", "CentroId" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_MedidasConcurrenciaCentro_TrabajosProgramadosCentro_TenantI~",
                        columns: x => new { x.TenantId, x.PrimerTrabajoId, x.CentroId },
                        principalTable: "TrabajosProgramadosCentro",
                        principalColumns: new[] { "TenantId", "Id", "CentroId" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_MedidasConcurrenciaCentro_TrabajosProgramadosCentro_Tenant~1",
                        columns: x => new { x.TenantId, x.SegundoTrabajoId, x.CentroId },
                        principalTable: "TrabajosProgramadosCentro",
                        principalColumns: new[] { "TenantId", "Id", "CentroId" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_MedidasConcurrenciaCentro_ZonasTrabajoCentro_TenantId_ZonaI~",
                        columns: x => new { x.TenantId, x.ZonaId, x.CentroId },
                        principalTable: "ZonasTrabajoCentro",
                        principalColumns: new[] { "TenantId", "Id", "CentroId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_MedidasConcurrenciaCentro_TenantId_MatrizId_CentroId",
                table: "MedidasConcurrenciaCentro",
                columns: new[] { "TenantId", "MatrizId", "CentroId" });

            migrationBuilder.CreateIndex(
                name: "IX_MedidasConcurrenciaCentro_TenantId_PrimerTrabajoId_CentroId",
                table: "MedidasConcurrenciaCentro",
                columns: new[] { "TenantId", "PrimerTrabajoId", "CentroId" });

            migrationBuilder.CreateIndex(
                name: "IX_MedidasConcurrenciaCentro_TenantId_SegundoTrabajoId_CentroId",
                table: "MedidasConcurrenciaCentro",
                columns: new[] { "TenantId", "SegundoTrabajoId", "CentroId" });

            migrationBuilder.CreateIndex(
                name: "IX_MedidasConcurrenciaCentro_TenantId_ZonaId_CentroId",
                table: "MedidasConcurrenciaCentro",
                columns: new[] { "TenantId", "ZonaId", "CentroId" });

            migrationBuilder.CreateIndex(
                name: "UX_MedidaConcurrenciaCentro_Cruce",
                table: "MedidasConcurrenciaCentro",
                columns: new[] { "TenantId", "MatrizId", "PrimerTrabajoId", "SegundoTrabajoId", "PrimeraVersion", "SegundaVersion" },
                unique: true);

            migrationBuilder.Sql("""
                ALTER TABLE public."MedidasConcurrenciaCentro" ENABLE ROW LEVEL SECURITY;
                ALTER TABLE ONLY public."MedidasConcurrenciaCentro" FORCE ROW LEVEL SECURITY;
                CREATE POLICY aislamiento_tenant ON public."MedidasConcurrenciaCentro"
                    USING ("TenantId" = (SELECT public.app_ctx_tenant_id()))
                    WITH CHECK ("TenantId" = (SELECT public.app_ctx_tenant_id())
                        AND "AcordadaPorUsuarioId" = (SELECT public.app_ctx_usuario_id()));
                REVOKE ALL ON TABLE public."MedidasConcurrenciaCentro" FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
                GRANT SELECT, INSERT ON TABLE public."MedidasConcurrenciaCentro" TO cae_app_runtime;
                CREATE FUNCTION public.app_proteger_medida_concurrencia_centro() RETURNS trigger
                LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp AS $guardia$
                BEGIN
                    IF NOT coalesce(public.app_ctx_valido(), false) OR NOT EXISTS (
                        SELECT 1 FROM public."MatricesConcurrenciaCentro" m
                          JOIN public."TrabajosProgramadosCentro" a ON a."TenantId" = m."TenantId" AND a."CentroId" = m."CentroId"
                          JOIN public."TrabajosProgramadosCentro" b ON b."TenantId" = m."TenantId" AND b."CentroId" = m."CentroId"
                         WHERE m."TenantId" = NEW."TenantId" AND m."CentroId" = NEW."CentroId" AND m."Id" = NEW."MatrizId"
                           AND NOT EXISTS (SELECT 1 FROM public."MatricesConcurrenciaCentro" posterior
                                           WHERE posterior."TenantId" = m."TenantId" AND posterior."CentroId" = m."CentroId"
                                             AND posterior."Revision" > m."Revision")
                           AND a."Id" = NEW."PrimerTrabajoId" AND b."Id" = NEW."SegundoTrabajoId"
                           AND a."Version" = NEW."PrimeraVersion" AND b."Version" = NEW."SegundaVersion"
                           AND a."ZonaId" = NEW."ZonaId" AND b."ZonaId" = NEW."ZonaId"
                           AND a."CanceladoEnUtc" IS NULL AND b."CanceladoEnUtc" IS NULL
                           AND NEW."DesdeUtc" = greatest(a."DesdeUtc", b."DesdeUtc")
                           AND NEW."HastaUtc" = least(a."HastaUtc", b."HastaUtc")
                           AND NEW."AcordadaEnUtc" >= greatest(a."ModificadoEnUtc", b."ModificadoEnUtc", m."ConfiguradaEnUtc")
                           AND (a."ContratoAccesoId", a."EmpresaContratistaId", a."ActividadId") <>
                               (b."ContratoAccesoId", b."EmpresaContratistaId", b."ActividadId")
                           AND EXISTS (SELECT 1 FROM generate_series(1, cardinality(m."ActividadesPorPares"), 2) i
                                       WHERE m."ActividadesPorPares"[i] = least(a."ActividadId", b."ActividadId")
                                         AND m."ActividadesPorPares"[i+1] = greatest(a."ActividadId", b."ActividadId"))
                         FOR SHARE OF a, b)
                    THEN
                        RAISE EXCEPTION 'La coincidencia ya no está vigente.'
                            USING ERRCODE = '23514', CONSTRAINT = 'CK_MedidaConcurrenciaCentro_Vigencia';
                    END IF;
                    IF (SELECT count(*) FROM public."TrabajosProgramadosCentro" t
                          JOIN public."ContratosAcceso" k ON k."TenantId" = t."TenantId" AND k."CentroId" = t."CentroId"
                          JOIN public."ParticipacionesContratoAcceso" p ON p."TenantId" = k."TenantId" AND p."ContratoAccesoId" = k."Id"
                          JOIN public."ActividadesContrato" a ON a."TenantId" = k."TenantId" AND a."ContratoAccesoId" = k."Id"
                         CROSS JOIN LATERAL (SELECT (t."DesdeUtc" AT TIME ZONE 'Europe/Madrid')::date AS inicio,
                              ((t."HastaUtc" - interval '1 microsecond') AT TIME ZONE 'Europe/Madrid')::date AS fin) dias
                         WHERE t."TenantId" = NEW."TenantId" AND t."CentroId" = NEW."CentroId"
                           AND t."Id" IN (NEW."PrimerTrabajoId", NEW."SegundoTrabajoId")
                           AND k."Id" = t."ContratoAccesoId" AND k."Estado" = 'Activo' AND NOT k."EstaEliminado"
                           AND k."FechaInicio" <= inicio AND (k."FechaFin" IS NULL OR k."FechaFin" >= fin)
                           AND (k."FechaCierreReal" IS NULL OR k."FechaCierreReal" >= fin)
                           AND p."Id" = t."ParticipacionContratoAccesoId" AND p."EmpresaContratistaId" = t."EmpresaContratistaId"
                           AND NOT p."EstaEliminado" AND p."FechaAlta" <= inicio
                           AND (p."Estado" = 'Activa' OR (p."Estado" = 'Retirada' AND p."FechaRetirada" > fin))
                           AND a."Id" = t."ActividadContratoId" AND a."ActividadId" = t."ActividadId" AND NOT a."EstaEliminado"
                           AND (a."CerradaEnUtc" IS NULL OR a."VigenteHasta" IS NOT NULL)
                           AND (a."VigenteDesde" IS NULL OR a."VigenteDesde" <= inicio)
                           AND (a."VigenteHasta" IS NULL OR a."VigenteHasta" >= fin)) <> 2
                    THEN
                        RAISE EXCEPTION 'Los contratos no cubren la planificación.'
                            USING ERRCODE = '23514', CONSTRAINT = 'CK_MedidaConcurrenciaCentro_Vigencia';
                    END IF;
                    IF NEW."HastaUtc" <= clock_timestamp() THEN
                        RAISE EXCEPTION 'La coincidencia ha terminado.'
                            USING ERRCODE = '23514', CONSTRAINT = 'CK_MedidaConcurrenciaCentro_Vigencia';
                    END IF;
                    RETURN NEW;
                END
                $guardia$;
                REVOKE ALL ON FUNCTION public.app_proteger_medida_concurrencia_centro() FROM PUBLIC;
                CREATE TRIGGER "TR_MedidaConcurrenciaCentro_Vigencia" BEFORE INSERT ON public."MedidasConcurrenciaCentro"
                    FOR EACH ROW EXECUTE FUNCTION public.app_proteger_medida_concurrencia_centro();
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
                LOCK TABLE public."MedidasConcurrenciaCentro" IN ACCESS EXCLUSIVE MODE;
                ALTER TABLE ONLY public."MedidasConcurrenciaCentro" NO FORCE ROW LEVEL SECURITY;
                DO $migracion$
                BEGIN
                    IF pg_catalog.row_security_active('public."MedidasConcurrenciaCentro"'::regclass)
                       OR EXISTS (SELECT 1 FROM public."MedidasConcurrenciaCentro") THEN
                        RAISE EXCEPTION 'No se pueden descartar las medidas acordadas.' USING ERRCODE = '23514';
                    END IF;
                END
                $migracion$;
                DROP TRIGGER "TR_MedidaConcurrenciaCentro_Vigencia" ON public."MedidasConcurrenciaCentro";
                DROP FUNCTION public.app_proteger_medida_concurrencia_centro();
                """.ReplaceLineEndings("\n"));

            migrationBuilder.DropTable(
                name: "MedidasConcurrenciaCentro");

            migrationBuilder.DropUniqueConstraint(
                name: "AK_TrabajosProgramadosCentro_TenantId_Id_CentroId",
                table: "TrabajosProgramadosCentro");

            migrationBuilder.DropUniqueConstraint(
                name: "AK_MatricesConcurrenciaCentro_TenantId_Id_CentroId",
                table: "MatricesConcurrenciaCentro");
        }
    }
}
