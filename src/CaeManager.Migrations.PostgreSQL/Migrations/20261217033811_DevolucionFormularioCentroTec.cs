using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <inheritdoc />
    public partial class DevolucionFormularioCentroTec : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddUniqueConstraint(
                name: "AK_GeneracionesFormularioCentroTec_TenantId_Id",
                table: "GeneracionesFormularioCentroTec",
                columns: new[] { "TenantId", "Id" });

            migrationBuilder.CreateTable(
                name: "DevolucionesFormularioCentroTec",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    GeneracionId = table.Column<Guid>(type: "uuid", nullable: false),
                    NumeroVersion = table.Column<int>(type: "integer", nullable: false),
                    AnteriorId = table.Column<Guid>(type: "uuid", nullable: true),
                    EdicionAnterior = table.Column<bool>(type: "boolean", nullable: false),
                    ArchivoUrl = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    HuellaSha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    SubidoPorUsuarioId = table.Column<Guid>(type: "uuid", nullable: false),
                    SubidoEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DevolucionesFormularioCentroTec", x => x.Id);
                    table.CheckConstraint("CK_DevolucionFormularioTec_Original", "((\"NumeroVersion\" = 1 AND \"AnteriorId\" IS NULL)\n OR (\"NumeroVersion\" > 1 AND \"AnteriorId\" IS NOT NULL AND \"AnteriorId\" <> \"Id\"))\nAND \"HuellaSha256\" COLLATE \"C\" ~ '^[0-9a-f]{64}$'\nAND starts_with(\"ArchivoUrl\", replace(\"TenantId\"::text, '-', '') || '/')\nAND length(\"ArchivoUrl\") > 33 AND strpos(substr(\"ArchivoUrl\", 34), '/') = 0\nAND strpos(\"ArchivoUrl\", '..') = 0 AND strpos(\"ArchivoUrl\", chr(92)) = 0");
                    table.ForeignKey(
                        name: "FK_DevolucionesFormularioCentroTec_GeneracionesFormularioCentr~",
                        columns: x => new { x.TenantId, x.GeneracionId },
                        principalTable: "GeneracionesFormularioCentroTec",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_DevolucionesFormularioCentroTec_TenantId_ArchivoUrl",
                table: "DevolucionesFormularioCentroTec",
                columns: new[] { "TenantId", "ArchivoUrl" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "UX_DevolucionFormularioTec_Version",
                table: "DevolucionesFormularioCentroTec",
                columns: new[] { "TenantId", "GeneracionId", "NumeroVersion" },
                unique: true);

            migrationBuilder.Sql("""
                ALTER TABLE public."DevolucionesFormularioCentroTec" ENABLE ROW LEVEL SECURITY;
                ALTER TABLE ONLY public."DevolucionesFormularioCentroTec" FORCE ROW LEVEL SECURITY;
                CREATE POLICY aislamiento_tenant ON public."DevolucionesFormularioCentroTec"
                    USING ("TenantId" = (SELECT public.app_ctx_tenant_id()))
                    WITH CHECK ("TenantId" = (SELECT public.app_ctx_tenant_id())
                        AND "SubidoPorUsuarioId" = (SELECT public.app_ctx_usuario_id()));
                REVOKE ALL ON TABLE public."DevolucionesFormularioCentroTec"
                    FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
                GRANT SELECT, INSERT ON TABLE public."DevolucionesFormularioCentroTec" TO cae_app_runtime;

                -- Sin fila si falta el vínculo o ya no se exige a todos los integrantes.
                -- Una edición sustituida se admite con aviso si sigue publicada otra para el mismo requisito e idioma.
                CREATE FUNCTION public.app_inbound_tec_copia_devolvible(p_generacion uuid)
                RETURNS TABLE("EdicionAnterior" boolean)
                LANGUAGE sql VOLATILE SECURITY INVOKER SET search_path = pg_catalog, pg_temp AS $copia$
                    SELECT x."PublicacionId" <> g."PublicacionId"
                      FROM public."GeneracionesFormularioCentroTec" g
                      JOIN public.app_inbound_tec_contratos_vinculados() c
                        ON c."ContratoAccesoId" = g."ContratoAccesoId" AND c."TenantTceId" = g."TenantTceId"
                       AND c."CentroId" = g."DestinatarioCentroId"
                      JOIN LATERAL public.app_inbound_tec_idiomas_formulario(g."ContratoAccesoId") x
                        ON x."ContratoAccesoId" = g."ContratoAccesoId" AND x."RequisitoId" = g."RequisitoId"
                       AND x."TipoDocumentoId" = g."TipoDocumentoTceId" AND x."Idioma" = g."Idioma"
                     WHERE g."Id" = p_generacion AND g."TenantId" = public.app_ctx_tenant_id()
                       AND public.app_ctx_valido() AND public.app_ctx_usuario_id() IS NOT NULL
                       AND EXISTS (SELECT 1 FROM public."Empresas" e
                                    WHERE e."TenantId" = g."TenantId" AND e."EsPropia" AND NOT e."EstaEliminado"
                                   HAVING count(*) = 1 AND bool_and(e."Id" = g."EmpresaId"))
                       AND ((x."Entidad" = 'Empresa' AND cardinality(g."Asignaciones") = 0)
                         OR (x."Entidad" = 'Trabajador' AND cardinality(g."Asignaciones") > 0
                             AND cardinality(g."Asignaciones") = (
                                SELECT count(DISTINCT a."TrabajadorId")
                                  FROM public."AsignacionesTrabajadorContratoAcceso" a
                                  JOIN public."Trabajadores" t ON t."Id" = a."TrabajadorId" AND t."TenantId" = a."TenantId"
                                  JOIN public.app_inbound_tec_requerimientos() r ON r."ContratoAccesoId" = a."ContratoAccesoId"
                                   AND r."CentroId" = a."CentroId" AND r."RequisitoId" = g."RequisitoId"
                                   AND r."TipoDocumentoId" = g."TipoDocumentoTceId"
                                   AND NOT (a."TrabajadorId" = ANY(coalesce(r."NoAplicaSujetoIds", '{}'::uuid[])))
                                   AND t."TipoContratacion" BETWEEN 0 AND 3
                                   AND (r."TiposContratacion" & (1 << t."TipoContratacion")) <> 0
                                 WHERE a."TenantId" = g."TenantId" AND a."TenantTceId" = g."TenantTceId"
                                   AND a."CentroId" = g."DestinatarioCentroId" AND a."ContratoAccesoId" = g."ContratoAccesoId"
                                   AND a."Id" = ANY(g."Asignaciones") AND a."Estado" = 'Confirmada' AND a."RetiradaEnUtc" IS NULL
                                   AND t."EmpresaId" = g."EmpresaId" AND NOT t."EstaEliminado" AND t."AnonimizadoEnUtc" IS NULL
                                   AND (t."FechaAltaEmpresa" IS NULL OR t."FechaAltaEmpresa" <= (statement_timestamp() AT TIME ZONE 'Europe/Madrid')::date)
                                   AND (t."FechaBajaEmpresa" IS NULL OR t."FechaBajaEmpresa" >= (statement_timestamp() AT TIME ZONE 'Europe/Madrid')::date))));
                $copia$;
                REVOKE ALL ON FUNCTION public.app_inbound_tec_copia_devolvible(uuid)
                    FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;
                GRANT EXECUTE ON FUNCTION public.app_inbound_tec_copia_devolvible(uuid) TO cae_app_runtime;

                CREATE FUNCTION public.app_proteger_devolucion_formulario_tec() RETURNS trigger
                LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp AS $guardia$
                BEGIN
                    NEW."EdicionAnterior" := (SELECT c."EdicionAnterior"
                        FROM public.app_inbound_tec_copia_devolvible(NEW."GeneracionId") c);
                    IF NEW."EdicionAnterior" IS NULL
                       OR NOT EXISTS (SELECT 1 FROM public."GeneracionesFormularioCentroTec" g
                                      WHERE g."Id" = NEW."GeneracionId" AND g."TenantId" = NEW."TenantId"
                                        AND g."GeneradoEnUtc" <= NEW."SubidoEnUtc"
                                        AND g."HuellaSha256" <> NEW."HuellaSha256" AND g."ArchivoUrl" <> NEW."ArchivoUrl")
                       OR (NEW."NumeroVersion" > 1 AND NOT EXISTS (
                           SELECT 1 FROM public."DevolucionesFormularioCentroTec" d
                            WHERE d."TenantId" = NEW."TenantId" AND d."GeneracionId" = NEW."GeneracionId"
                              AND d."Id" = NEW."AnteriorId" AND d."NumeroVersion" = NEW."NumeroVersion" - 1
                              AND d."SubidoEnUtc" <= NEW."SubidoEnUtc"
                              AND d."HuellaSha256" <> NEW."HuellaSha256")) THEN
                        RAISE EXCEPTION 'No se puede asociar esta devolución a la copia y versión indicadas.'
                            USING ERRCODE = '23514', CONSTRAINT = 'CK_DevolucionFormularioTec_Vigencia';
                    END IF;
                    RETURN NEW;
                END
                $guardia$;
                REVOKE ALL ON FUNCTION public.app_proteger_devolucion_formulario_tec() FROM PUBLIC;
                CREATE TRIGGER "TR_DevolucionFormularioTec_Vigencia" BEFORE INSERT
                    ON public."DevolucionesFormularioCentroTec"
                    FOR EACH ROW EXECUTE FUNCTION public.app_proteger_devolucion_formulario_tec();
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
                LOCK TABLE public."DevolucionesFormularioCentroTec" IN ACCESS EXCLUSIVE MODE;
                ALTER TABLE ONLY public."DevolucionesFormularioCentroTec" NO FORCE ROW LEVEL SECURITY;
                DO $migracion$
                BEGIN
                    IF pg_catalog.row_security_active('public."DevolucionesFormularioCentroTec"'::regclass)
                       OR EXISTS (SELECT 1 FROM public."DevolucionesFormularioCentroTec") THEN
                        RAISE EXCEPTION 'No se puede acreditar que la tabla de devoluciones esté vacía.';
                    END IF;
                END
                $migracion$;
                DROP TRIGGER "TR_DevolucionFormularioTec_Vigencia" ON public."DevolucionesFormularioCentroTec";
                DROP FUNCTION public.app_proteger_devolucion_formulario_tec();
                DROP FUNCTION public.app_inbound_tec_copia_devolvible(uuid);
                """.ReplaceLineEndings("\n"));

            migrationBuilder.DropTable(
                name: "DevolucionesFormularioCentroTec");

            migrationBuilder.DropUniqueConstraint(
                name: "AK_GeneracionesFormularioCentroTec_TenantId_Id",
                table: "GeneracionesFormularioCentroTec");
        }
    }
}
