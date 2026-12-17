using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <inheritdoc />
    public partial class GeneracionFormularioCentroTec : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "GeneracionesFormularioCentroTec",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantTceId = table.Column<Guid>(type: "uuid", nullable: false),
                    DestinatarioCentroId = table.Column<Guid>(type: "uuid", nullable: false),
                    ContratoAccesoId = table.Column<Guid>(type: "uuid", nullable: false),
                    EmpresaId = table.Column<Guid>(type: "uuid", nullable: false),
                    RequisitoId = table.Column<Guid>(type: "uuid", nullable: false),
                    TipoDocumentoTceId = table.Column<Guid>(type: "uuid", nullable: false),
                    PublicacionId = table.Column<Guid>(type: "uuid", nullable: false),
                    VersionOrigenId = table.Column<Guid>(type: "uuid", nullable: false),
                    NumeroVersion = table.Column<int>(type: "integer", nullable: false),
                    Idioma = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    ArchivoUrl = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    HuellaSha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    GeneradoPorUsuarioId = table.Column<Guid>(type: "uuid", nullable: false),
                    GeneradoEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ConAvisos = table.Column<bool>(type: "boolean", nullable: false),
                    Asignaciones = table.Column<Guid[]>(type: "uuid[]", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_GeneracionesFormularioCentroTec", x => x.Id);
                    table.CheckConstraint("CK_GeneracionFormularioTec_Origen", "\"TenantId\" <> \"TenantTceId\" AND \"NumeroVersion\" > 0\nAND \"Idioma\" COLLATE \"C\" ~ '^[a-z]{2,3}(-[a-z]{2,8})*$'\nAND \"HuellaSha256\" COLLATE \"C\" ~ '^[0-9a-f]{64}$'\nAND starts_with(\"ArchivoUrl\", replace(\"TenantId\"::text, '-', '') || '/')\nAND length(\"ArchivoUrl\") > 33 AND strpos(substr(\"ArchivoUrl\", 34), '/') = 0\nAND strpos(\"ArchivoUrl\", '..') = 0 AND strpos(\"ArchivoUrl\", chr(92)) = 0\nAND cardinality(\"Asignaciones\") <= 200 AND coalesce(array_ndims(\"Asignaciones\"), 1) = 1\nAND array_position(\"Asignaciones\", NULL) IS NULL");
                    table.ForeignKey(
                        name: "FK_GeneracionesFormularioCentroTec_Empresas_TenantId_EmpresaId",
                        columns: x => new { x.TenantId, x.EmpresaId },
                        principalTable: "Empresas",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_GeneracionesFormularioCentroTec_TenantId_ArchivoUrl",
                table: "GeneracionesFormularioCentroTec",
                columns: new[] { "TenantId", "ArchivoUrl" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_GeneracionesFormularioCentroTec_TenantId_ContratoAccesoId_R~",
                table: "GeneracionesFormularioCentroTec",
                columns: new[] { "TenantId", "ContratoAccesoId", "RequisitoId", "GeneradoEnUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_GeneracionesFormularioCentroTec_TenantId_EmpresaId",
                table: "GeneracionesFormularioCentroTec",
                columns: new[] { "TenantId", "EmpresaId" });

            migrationBuilder.Sql("""
                ALTER TABLE public."GeneracionesFormularioCentroTec" ENABLE ROW LEVEL SECURITY;
                ALTER TABLE ONLY public."GeneracionesFormularioCentroTec" FORCE ROW LEVEL SECURITY;
                CREATE POLICY aislamiento_tenant ON public."GeneracionesFormularioCentroTec"
                    USING ("TenantId" = (SELECT public.app_ctx_tenant_id()))
                    WITH CHECK ("TenantId" = (SELECT public.app_ctx_tenant_id())
                        AND "GeneradoPorUsuarioId" = (SELECT public.app_ctx_usuario_id()));
                REVOKE ALL ON TABLE public."GeneracionesFormularioCentroTec"
                    FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
                GRANT SELECT, INSERT ON TABLE public."GeneracionesFormularioCentroTec" TO cae_app_runtime;

                CREATE FUNCTION public.app_proteger_generacion_formulario_tec() RETURNS trigger
                LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp AS $guardia$
                DECLARE
                    cantidad integer := cardinality(NEW."Asignaciones");
                    hoy date := (statement_timestamp() AT TIME ZONE 'Europe/Madrid')::date;
                BEGIN
                    IF NOT EXISTS (
                        SELECT 1 FROM public.app_inbound_tec_formulario(
                            NEW."ContratoAccesoId", NEW."PublicacionId", NEW."Idioma") f
                        JOIN public.app_inbound_tec_contratos_vinculados() c
                          ON c."ContratoAccesoId" = f."ContratoAccesoId" AND c."TenantTceId" = f."TenantPropietarioId"
                        WHERE c."CentroId" = NEW."DestinatarioCentroId" AND f."TenantPropietarioId" = NEW."TenantTceId"
                          AND f."RequisitoId" = NEW."RequisitoId" AND f."TipoDocumentoId" = NEW."TipoDocumentoTceId"
                          AND f."VersionId" = NEW."VersionOrigenId" AND f."NumeroVersion" = NEW."NumeroVersion"
                          AND f."Idioma" = NEW."Idioma" AND f."PublicacionId" = NEW."PublicacionId"
                          AND ((f."Entidad" = 'Empresa' AND cantidad = 0)
                            OR (f."Entidad" = 'Trabajador' AND cantidad BETWEEN 1 AND 200
                                AND (cantidad = 1 OR f."FilasPorPagina" IS NOT NULL))))
                    OR NOT EXISTS (
                        SELECT 1 FROM public."Empresas" e
                        WHERE e."TenantId" = NEW."TenantId" AND e."EsPropia" AND NOT e."EstaEliminado"
                        HAVING count(*) = 1 AND bool_and(e."Id" = NEW."EmpresaId"))
                    OR cantidad <> (
                        SELECT count(DISTINCT a."TrabajadorId") FROM public."AsignacionesTrabajadorContratoAcceso" a
                        JOIN public."Trabajadores" t ON t."Id" = a."TrabajadorId" AND t."TenantId" = a."TenantId"
                        JOIN public.app_inbound_tec_requerimientos() r ON r."ContratoAccesoId" = a."ContratoAccesoId"
                          AND r."CentroId" = a."CentroId" AND r."RequisitoId" = NEW."RequisitoId"
                          AND r."TipoDocumentoId" = NEW."TipoDocumentoTceId"
                          AND NOT (a."TrabajadorId" = ANY(coalesce(r."NoAplicaSujetoIds", '{}'::uuid[])))
                          AND t."TipoContratacion" BETWEEN 0 AND 3
                          AND (r."TiposContratacion" & (1 << t."TipoContratacion")) <> 0
                        WHERE a."TenantId" = NEW."TenantId" AND a."TenantTceId" = NEW."TenantTceId"
                          AND a."CentroId" = NEW."DestinatarioCentroId" AND a."ContratoAccesoId" = NEW."ContratoAccesoId"
                          AND a."Id" = ANY(NEW."Asignaciones") AND a."Estado" = 'Confirmada' AND a."RetiradaEnUtc" IS NULL
                          AND t."EmpresaId" = NEW."EmpresaId" AND NOT t."EstaEliminado" AND t."AnonimizadoEnUtc" IS NULL
                          AND (t."FechaAltaEmpresa" IS NULL OR t."FechaAltaEmpresa" <= hoy)
                          AND (t."FechaBajaEmpresa" IS NULL OR t."FechaBajaEmpresa" >= hoy)) THEN
                        RAISE EXCEPTION 'La generación no corresponde al formulario y a las asignaciones vigentes.'
                            USING ERRCODE = '23514', CONSTRAINT = 'CK_GeneracionFormularioTec_Vigencia';
                    END IF;
                    RETURN NEW;
                END
                $guardia$;
                REVOKE ALL ON FUNCTION public.app_proteger_generacion_formulario_tec() FROM PUBLIC;
                CREATE TRIGGER "TR_GeneracionFormularioTec_Vigencia" BEFORE INSERT
                    ON public."GeneracionesFormularioCentroTec"
                    FOR EACH ROW EXECUTE FUNCTION public.app_proteger_generacion_formulario_tec();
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
                LOCK TABLE public."GeneracionesFormularioCentroTec" IN ACCESS EXCLUSIVE MODE;
                ALTER TABLE ONLY public."GeneracionesFormularioCentroTec" NO FORCE ROW LEVEL SECURITY;
                DO $migracion$
                BEGIN
                    IF pg_catalog.row_security_active('public."GeneracionesFormularioCentroTec"'::regclass)
                       OR EXISTS (SELECT 1 FROM public."GeneracionesFormularioCentroTec") THEN
                        RAISE EXCEPTION 'No se puede acreditar que la tabla de generaciones esté vacía.';
                    END IF;
                END
                $migracion$;
                DROP TRIGGER "TR_GeneracionFormularioTec_Vigencia" ON public."GeneracionesFormularioCentroTec";
                DROP FUNCTION public.app_proteger_generacion_formulario_tec();
                """.ReplaceLineEndings("\n"));

            migrationBuilder.DropTable(
                name: "GeneracionesFormularioCentroTec");
        }
    }
}
