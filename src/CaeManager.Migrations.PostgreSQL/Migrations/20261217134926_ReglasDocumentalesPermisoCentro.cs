using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <inheritdoc />
    public partial class ReglasDocumentalesPermisoCentro : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ReglasDocumentalesPermisoCentro",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CentroId = table.Column<Guid>(type: "uuid", nullable: false),
                    ActividadId = table.Column<Guid>(type: "uuid", nullable: false),
                    Tipo = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Revision = table.Column<int>(type: "integer", nullable: false),
                    AnteriorId = table.Column<Guid>(type: "uuid", nullable: true),
                    ConfiguradaPorUsuarioId = table.Column<Guid>(type: "uuid", nullable: false),
                    ConfiguradaEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Formacion = table.Column<Guid[]>(type: "uuid[]", nullable: false),
                    EntregaEpi = table.Column<Guid[]>(type: "uuid[]", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReglasDocumentalesPermisoCentro", x => x.Id);
                    table.CheckConstraint("CK_ReglaDocumentalPermisoCentro_Datos", "((\"Revision\" = 1 AND \"AnteriorId\" IS NULL AND cardinality(\"Formacion\") + cardinality(\"EntregaEpi\") > 0)\n    OR (\"Revision\" > 1 AND \"AnteriorId\" IS NOT NULL AND \"AnteriorId\" <> \"Id\"))\nAND \"Tipo\" IN ('EnCaliente', 'EnAltura', 'EspacioConfinado', 'Electrico')\nAND cardinality(\"Formacion\") <= 100 AND cardinality(\"EntregaEpi\") <= 100\nAND coalesce(array_ndims(\"Formacion\"), 1) = 1 AND coalesce(array_lower(\"Formacion\", 1), 1) = 1\nAND coalesce(array_ndims(\"EntregaEpi\"), 1) = 1 AND coalesce(array_lower(\"EntregaEpi\", 1), 1) = 1\nAND array_position(\"Formacion\", NULL) IS NULL AND array_position(\"EntregaEpi\", NULL) IS NULL\nAND NOT (\"Formacion\" && \"EntregaEpi\")");
                    table.ForeignKey(
                        name: "FK_ReglasDocumentalesPermisoCentro_Centros_TenantId_CentroId",
                        columns: x => new { x.TenantId, x.CentroId },
                        principalTable: "Centros",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "UX_ReglaDocumentalPermisoCentro_Revision",
                table: "ReglasDocumentalesPermisoCentro",
                columns: new[] { "TenantId", "CentroId", "ActividadId", "Tipo", "Revision" },
                unique: true);

            migrationBuilder.Sql("""
                ALTER TABLE public."ReglasDocumentalesPermisoCentro" ENABLE ROW LEVEL SECURITY;
                ALTER TABLE ONLY public."ReglasDocumentalesPermisoCentro" FORCE ROW LEVEL SECURITY;
                CREATE POLICY aislamiento_tenant ON public."ReglasDocumentalesPermisoCentro"
                    USING ("TenantId" = (SELECT public.app_ctx_tenant_id()))
                    WITH CHECK ("TenantId" = (SELECT public.app_ctx_tenant_id())
                        AND "ConfiguradaPorUsuarioId" = (SELECT public.app_ctx_usuario_id()));
                REVOKE ALL ON TABLE public."ReglasDocumentalesPermisoCentro"
                    FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
                GRANT SELECT, INSERT ON TABLE public."ReglasDocumentalesPermisoCentro" TO cae_app_runtime;

                CREATE FUNCTION public.app_proteger_regla_documental_permiso() RETURNS trigger
                LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp AS $guardia$
                DECLARE
                    cantidad integer := cardinality(NEW."Formacion") + cardinality(NEW."EntregaEpi");
                BEGIN
                    IF NOT coalesce(public.app_ctx_valido(), false)
                       OR NEW."TenantId" IS DISTINCT FROM public.app_ctx_tenant_id()
                       OR NEW."ConfiguradaPorUsuarioId" IS DISTINCT FROM public.app_ctx_usuario_id()
                       OR NOT isfinite(NEW."ConfiguradaEnUtc") OR cantidad > 200
                       OR NOT EXISTS (SELECT 1 FROM public."Centros" c WHERE c."TenantId" = NEW."TenantId"
                                      AND c."Id" = NEW."CentroId" AND NOT c."EstaEliminado")
                       OR (NEW."Revision" > 1 AND NOT EXISTS (
                           SELECT 1 FROM public."ReglasDocumentalesPermisoCentro" r
                            WHERE r."TenantId" = NEW."TenantId" AND r."CentroId" = NEW."CentroId"
                              AND r."ActividadId" = NEW."ActividadId" AND r."Tipo" = NEW."Tipo"
                              AND r."Id" = NEW."AnteriorId" AND r."Revision" = NEW."Revision" - 1
                              AND r."ConfiguradaEnUtc" <= NEW."ConfiguradaEnUtc"
                              AND (r."Formacion" <> NEW."Formacion" OR r."EntregaEpi" <> NEW."EntregaEpi")))
                       OR NEW."Formacion" <> ARRAY(SELECT DISTINCT x FROM unnest(NEW."Formacion") x ORDER BY x)
                       OR NEW."EntregaEpi" <> ARRAY(SELECT DISTINCT x FROM unnest(NEW."EntregaEpi") x ORDER BY x)
                       OR (cantidad > 0 AND NOT EXISTS (
                           SELECT 1 FROM public."CatalogoActividades" a WHERE a."Id" = NEW."ActividadId" AND a."Activa"))
                       OR cantidad <> (
                           SELECT count(*) FROM public."RequisitosPlantilla" r
                           JOIN public."PlantillasRequisitos" p ON p."TenantId" = r."TenantId" AND p."Id" = r."PlantillaId"
                           JOIN public."TiposDocumento" t ON t."TenantId" = r."TenantId" AND t."Id" = r."TipoDocumentoId"
                           WHERE r."TenantId" = NEW."TenantId" AND r."Activo" AND r."Entidad" = 'Trabajador'
                             AND p."Activa" AND NOT p."EstaEliminado" AND p."Tipo" = 'PorActividad'
                             AND p."ActividadId" = NEW."ActividadId" AND NOT t."Archivado"
                             AND t."Sensibilidad" <> 'CategoriaEspecialSalud'
                             AND ((r."Id" = ANY(NEW."Formacion") AND t."Grupo" = 'FormacionPrl')
                               OR (r."Id" = ANY(NEW."EntregaEpi") AND t."Grupo" = 'InformacionYEpi')))
                    THEN
                        RAISE EXCEPTION 'Revisa la versión, el Centro, la Actividad y los requisitos seleccionados.'
                            USING ERRCODE = '23514', CONSTRAINT = 'CK_ReglaDocumentalPermisoCentro_Vigencia';
                    END IF;
                    RETURN NEW;
                END
                $guardia$;
                REVOKE ALL ON FUNCTION public.app_proteger_regla_documental_permiso() FROM PUBLIC;
                CREATE TRIGGER "TR_ReglaDocumentalPermisoCentro_Vigencia" BEFORE INSERT
                    ON public."ReglasDocumentalesPermisoCentro"
                    FOR EACH ROW EXECUTE FUNCTION public.app_proteger_regla_documental_permiso();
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
                LOCK TABLE public."ReglasDocumentalesPermisoCentro" IN ACCESS EXCLUSIVE MODE;
                ALTER TABLE ONLY public."ReglasDocumentalesPermisoCentro" NO FORCE ROW LEVEL SECURITY;
                DO $migracion$
                BEGIN
                    IF pg_catalog.row_security_active('public."ReglasDocumentalesPermisoCentro"'::regclass)
                       OR EXISTS (SELECT 1 FROM public."ReglasDocumentalesPermisoCentro") THEN
                        RAISE EXCEPTION 'No se puede descartar el historial documental de permisos.';
                    END IF;
                END
                $migracion$;
                DROP TRIGGER "TR_ReglaDocumentalPermisoCentro_Vigencia" ON public."ReglasDocumentalesPermisoCentro";
                DROP FUNCTION public.app_proteger_regla_documental_permiso();
                """.ReplaceLineEndings("\n"));

            migrationBuilder.DropTable(
                name: "ReglasDocumentalesPermisoCentro");
        }
    }
}
