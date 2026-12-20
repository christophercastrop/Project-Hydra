using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <inheritdoc />
    public partial class PublicacionFormularioCentro : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "PublicacionesFormularioCentro",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CentroId = table.Column<Guid>(type: "uuid", nullable: false),
                    RequisitoId = table.Column<Guid>(type: "uuid", nullable: false),
                    PlantillaDocumentoVersionId = table.Column<Guid>(type: "uuid", nullable: false),
                    Idioma = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    HuellaSha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    CamposAbiertos = table.Column<Guid[]>(type: "uuid[]", nullable: false),
                    Columnas = table.Column<Guid[]>(type: "uuid[]", nullable: false),
                    FilasPorPagina = table.Column<int>(type: "integer", nullable: true),
                    Paso = table.Column<double>(type: "double precision", nullable: true),
                    PublicadaPorUsuarioId = table.Column<Guid>(type: "uuid", nullable: false),
                    PublicadaEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    RetiradaPorUsuarioId = table.Column<Guid>(type: "uuid", nullable: true),
                    RetiradaEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PublicacionesFormularioCentro", x => x.Id);
                    table.CheckConstraint("CK_PublicacionFormulario_Retirada", "(\"RetiradaEnUtc\" IS NULL AND \"RetiradaPorUsuarioId\" IS NULL)\nOR (\"RetiradaEnUtc\" IS NOT NULL AND \"RetiradaPorUsuarioId\" IS NOT NULL\n    AND \"RetiradaPorUsuarioId\" <> '00000000-0000-0000-0000-000000000000'\n    AND \"RetiradaEnUtc\" >= \"PublicadaEnUtc\")");
                    table.CheckConstraint("CK_PublicacionFormulario_Tabla", "array_position(\"CamposAbiertos\", NULL) IS NULL AND array_position(\"Columnas\", NULL) IS NULL\nAND ((cardinality(\"Columnas\") = 0 AND \"FilasPorPagina\" IS NULL AND \"Paso\" IS NULL)\n    OR (cardinality(\"Columnas\") > 0 AND \"FilasPorPagina\" IS NOT NULL AND \"Paso\" IS NOT NULL\n        AND \"FilasPorPagina\" BETWEEN 1 AND 200 AND \"Paso\" > 0 AND \"Paso\" < 'Infinity'::double precision))");
                    table.CheckConstraint("CK_PublicacionFormulario_Version", "\"Idioma\" COLLATE \"C\" ~ '^[a-z]{2,3}(-[a-z]{2,8})*$'\nAND \"HuellaSha256\" COLLATE \"C\" ~ '^[0-9a-f]{64}$'\nAND \"PublicadaPorUsuarioId\" <> '00000000-0000-0000-0000-000000000000'");
                    table.ForeignKey(
                        name: "FK_PublicacionesFormularioCentro_Centros_TenantId_CentroId",
                        columns: x => new { x.TenantId, x.CentroId },
                        principalTable: "Centros",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PublicacionesFormularioCentro_PlantillasDocumentoVersion_Te~",
                        columns: x => new { x.TenantId, x.PlantillaDocumentoVersionId },
                        principalTable: "PlantillasDocumentoVersion",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PublicacionesFormularioCentro_RequisitosPlantilla_TenantId_~",
                        columns: x => new { x.TenantId, x.RequisitoId },
                        principalTable: "RequisitosPlantilla",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_PublicacionesFormularioCentro_TenantId_PlantillaDocumentoVe~",
                table: "PublicacionesFormularioCentro",
                columns: new[] { "TenantId", "PlantillaDocumentoVersionId" });

            migrationBuilder.CreateIndex(
                name: "IX_PublicacionesFormularioCentro_TenantId_RequisitoId",
                table: "PublicacionesFormularioCentro",
                columns: new[] { "TenantId", "RequisitoId" });

            migrationBuilder.CreateIndex(
                name: "UX_PublicacionFormulario_Activa",
                table: "PublicacionesFormularioCentro",
                columns: new[] { "TenantId", "CentroId", "RequisitoId", "Idioma" },
                unique: true,
                filter: "\"RetiradaEnUtc\" IS NULL");

            migrationBuilder.Sql("""
                ALTER TABLE public."PublicacionesFormularioCentro" ENABLE ROW LEVEL SECURITY;
                ALTER TABLE ONLY public."PublicacionesFormularioCentro" FORCE ROW LEVEL SECURITY;
                CREATE POLICY aislamiento_tenant ON public."PublicacionesFormularioCentro"
                    USING ("TenantId" = (SELECT public.app_ctx_tenant_id()))
                    WITH CHECK ("TenantId" = (SELECT public.app_ctx_tenant_id()));
                REVOKE ALL ON TABLE public."PublicacionesFormularioCentro"
                    FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
                GRANT SELECT ON TABLE public."PublicacionesFormularioCentro" TO cae_app_runtime;

                CREATE FUNCTION public.app_proteger_publicacion_formulario() RETURNS trigger
                LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp AS $guardia$
                BEGIN
                    IF TG_OP = 'UPDATE' THEN
                        IF OLD."RetiradaEnUtc" IS NOT NULL OR NEW."RetiradaEnUtc" IS NULL
                            OR (to_jsonb(OLD) - 'RetiradaEnUtc' - 'RetiradaPorUsuarioId')
                                IS DISTINCT FROM (to_jsonb(NEW) - 'RetiradaEnUtc' - 'RetiradaPorUsuarioId') THEN
                            RAISE EXCEPTION 'Solo se permite retirar una publicación vigente.' USING ERRCODE = '23514';
                        END IF;
                        RETURN NEW;
                    END IF;
                    IF TG_OP <> 'INSERT' OR NEW."RetiradaEnUtc" IS NOT NULL THEN
                        RAISE EXCEPTION 'No se puede borrar ni publicar una edición retirada.' USING ERRCODE = '23514';
                    END IF;
                    IF NOT EXISTS (
                        SELECT 1 FROM public."RequisitosPlantilla" r
                        JOIN public."PlantillasRequisitos" pr ON pr."TenantId" = r."TenantId" AND pr."Id" = r."PlantillaId"
                        JOIN public."Centros" c ON c."TenantId" = pr."TenantId" AND c."Id" = pr."CentroId"
                        JOIN public."TiposDocumento" t ON t."TenantId" = r."TenantId" AND t."Id" = r."TipoDocumentoId"
                        JOIN public."PlantillasDocumento" p ON p."TenantId" = t."TenantId" AND p."TipoDocumentoId" = t."Id"
                            AND p."CentroId" = c."Id" AND (p."ClienteId" IS NULL OR p."ClienteId" = c."ClienteId")
                        JOIN public."PlantillasDocumentoVersion" v ON v."TenantId" = p."TenantId"
                            AND v."Id" = p."VersionActualId" AND v."PlantillaDocumentoId" = p."Id"
                        WHERE r."TenantId" = NEW."TenantId" AND r."Id" = NEW."RequisitoId" AND c."Id" = NEW."CentroId"
                            AND NOT c."EstaEliminado" AND pr."Activa" AND NOT pr."EstaEliminado"
                            AND r."Activo" AND r."AmbitoDocumento" = 'EspecificoCentro' AND r."Entidad" IN ('Empresa', 'Trabajador')
                            AND NOT t."Archivado" AND t."Sensibilidad" <> 'CategoriaEspecialSalud'
                            AND p."AmbitoAplicacion" = t."AmbitoAplicacion" AND p."AmbitoAplicacion" = r."Entidad"
                            AND p."Origen" = 'Externa' AND p."Estado" = 'Activa' AND p."FormatoOrigen" IN ('PdfVisual', 'PdfConCampos')
                            AND (cardinality(NEW."Columnas") = 0 OR
                                (p."FormatoOrigen" = 'PdfVisual' AND r."Entidad" = 'Trabajador'
                                AND EXISTS (SELECT 1 FROM public."PlantillasElemento" e
                                    WHERE e."TenantId" = v."TenantId" AND e."PlantillaDocumentoVersionId" = v."Id"
                                        AND e."Id" = ANY(NEW."Columnas")
                                        AND e."FuenteDato" IN ('TrabajadorNombreCompleto', 'TrabajadorDni'))))
                            AND NOT EXISTS (
                                SELECT 1 FROM public."PlantillasElemento" e
                                WHERE e."TenantId" = v."TenantId" AND e."PlantillaDocumentoVersionId" = v."Id"
                                    AND (e."Tipo" = 'Imagen'
                                        OR (e."Tipo" = 'Firma' AND (e."Id" = ANY(NEW."CamposAbiertos") OR e."FuenteDato" IS NOT NULL))
                                        OR (e."Tipo" <> 'Firma' AND (e."FuenteDato" IS NULL OR e."FuenteDato" NOT IN (
                                            'Manual', 'TrabajadorNombreCompleto', 'TrabajadorDni', 'TrabajadorPuesto',
                                            'EmpresaRazonSocial', 'EmpresaCif', 'ClienteRazonSocial', 'CentroNombre', 'CentroDireccion',
                                            'DocumentoFechaGeneracion', 'EmpresaResponsablePrl', 'EmpresaRepresentanteLegal', 'Constante')))
                                        OR (e."FuenteDato" = 'Manual' AND NOT e."Id" = ANY(NEW."CamposAbiertos"))
                                        OR (e."FuenteDato" IN ('TrabajadorNombreCompleto', 'TrabajadorDni', 'TrabajadorPuesto')
                                            AND (r."Entidad" <> 'Trabajador' OR
                                                (cardinality(NEW."Columnas") > 0 AND NOT e."Id" = ANY(NEW."Columnas"))))))
                            AND v."Id" = NEW."PlantillaDocumentoVersionId" AND v."EstadoConfiguracion" = 'Confirmada'
                            AND v."ConfirmadaEnUtc" <= NEW."PublicadaEnUtc" AND btrim(v."ArchivoOriginalUrl") <> ''
                            AND lower(v."HashSha256ArchivoOriginal") = NEW."HuellaSha256"
                            AND EXISTS (SELECT 1 FROM public."PlantillasElemento" e
                                WHERE e."TenantId" = v."TenantId" AND e."PlantillaDocumentoVersionId" = v."Id")
                    ) THEN
                        RAISE EXCEPTION 'La versión no corresponde al requisito vigente del Centro.' USING ERRCODE = '23514';
                    END IF;
                    IF array_ndims(NEW."CamposAbiertos") > 1 OR array_ndims(NEW."Columnas") > 1
                        OR cardinality(NEW."CamposAbiertos") <> (SELECT count(DISTINCT id) FROM unnest(NEW."CamposAbiertos") id)
                        OR cardinality(NEW."Columnas") <> (SELECT count(DISTINCT id) FROM unnest(NEW."Columnas") id)
                        OR EXISTS (
                            SELECT 1 FROM unnest(NEW."CamposAbiertos" || NEW."Columnas") campo
                            WHERE campo = '00000000-0000-0000-0000-000000000000'
                               OR NOT EXISTS (SELECT 1 FROM public."PlantillasElemento" e
                                   WHERE e."TenantId" = NEW."TenantId" AND e."PlantillaDocumentoVersionId" = NEW."PlantillaDocumentoVersionId"
                                       AND e."Id" = campo)
                        ) THEN
                        RAISE EXCEPTION 'La publicación contiene campos ajenos o repetidos.' USING ERRCODE = '23514';
                    END IF;
                    RETURN NEW;
                END
                $guardia$;
                REVOKE ALL ON FUNCTION public.app_proteger_publicacion_formulario() FROM PUBLIC;
                CREATE TRIGGER "TR_PublicacionFormulario_Vigencia"
                    BEFORE INSERT OR UPDATE OR DELETE ON public."PublicacionesFormularioCentro"
                    FOR EACH ROW EXECUTE FUNCTION public.app_proteger_publicacion_formulario();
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
                LOCK TABLE public."PublicacionesFormularioCentro" IN ACCESS EXCLUSIVE MODE;
                ALTER TABLE ONLY public."PublicacionesFormularioCentro" NO FORCE ROW LEVEL SECURITY;
                DO $migracion$
                BEGIN
                    IF pg_catalog.row_security_active('public."PublicacionesFormularioCentro"'::regclass)
                       OR EXISTS (SELECT 1 FROM public."PublicacionesFormularioCentro") THEN
                        RAISE EXCEPTION 'No se puede acreditar que la tabla de publicaciones esté vacía.';
                    END IF;
                END
                $migracion$;
                DROP TRIGGER "TR_PublicacionFormulario_Vigencia" ON public."PublicacionesFormularioCentro";
                DROP FUNCTION public.app_proteger_publicacion_formulario();
                """.ReplaceLineEndings("\n"));

            migrationBuilder.DropTable(
                name: "PublicacionesFormularioCentro");
        }
    }
}
