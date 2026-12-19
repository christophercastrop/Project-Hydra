using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <inheritdoc />
    public partial class MatrizConcurrenciaCentro : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "MatricesConcurrenciaCentro",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CentroId = table.Column<Guid>(type: "uuid", nullable: false),
                    Revision = table.Column<int>(type: "integer", nullable: false),
                    AnteriorId = table.Column<Guid>(type: "uuid", nullable: true),
                    ConfiguradaPorUsuarioId = table.Column<Guid>(type: "uuid", nullable: false),
                    ConfiguradaEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ActividadesPorPares = table.Column<Guid[]>(type: "uuid[]", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MatricesConcurrenciaCentro", x => x.Id);
                    table.CheckConstraint("CK_MatrizConcurrenciaCentro_Pares", "((\"Revision\" = 1 AND \"AnteriorId\" IS NULL AND cardinality(\"ActividadesPorPares\") > 0)\n    OR (\"Revision\" > 1 AND \"AnteriorId\" IS NOT NULL AND \"AnteriorId\" <> \"Id\"))\nAND cardinality(\"ActividadesPorPares\") <= 1000 AND cardinality(\"ActividadesPorPares\") % 2 = 0\nAND coalesce(array_ndims(\"ActividadesPorPares\"), 1) = 1 AND coalesce(array_lower(\"ActividadesPorPares\", 1), 1) = 1\nAND array_position(\"ActividadesPorPares\", NULL) IS NULL");
                    table.ForeignKey(
                        name: "FK_MatricesConcurrenciaCentro_Centros_TenantId_CentroId",
                        columns: x => new { x.TenantId, x.CentroId },
                        principalTable: "Centros",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "UX_MatrizConcurrenciaCentro_Revision",
                table: "MatricesConcurrenciaCentro",
                columns: new[] { "TenantId", "CentroId", "Revision" },
                unique: true);

            migrationBuilder.Sql("""
                ALTER TABLE public."MatricesConcurrenciaCentro" ENABLE ROW LEVEL SECURITY;
                ALTER TABLE ONLY public."MatricesConcurrenciaCentro" FORCE ROW LEVEL SECURITY;
                CREATE POLICY aislamiento_tenant ON public."MatricesConcurrenciaCentro"
                    USING ("TenantId" = (SELECT public.app_ctx_tenant_id()))
                    WITH CHECK ("TenantId" = (SELECT public.app_ctx_tenant_id())
                        AND "ConfiguradaPorUsuarioId" = (SELECT public.app_ctx_usuario_id()));
                REVOKE ALL ON TABLE public."MatricesConcurrenciaCentro"
                    FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
                GRANT SELECT, INSERT ON TABLE public."MatricesConcurrenciaCentro" TO cae_app_runtime;

                CREATE FUNCTION public.app_proteger_matriz_concurrencia() RETURNS trigger
                LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp AS $guardia$
                DECLARE
                    previa uuid[];
                    pares uuid[] := NEW."ActividadesPorPares";
                BEGIN
                    IF NEW."Revision" > 1 THEN
                        SELECT m."ActividadesPorPares" INTO previa FROM public."MatricesConcurrenciaCentro" m
                         WHERE m."TenantId" = NEW."TenantId" AND m."CentroId" = NEW."CentroId"
                           AND m."Id" = NEW."AnteriorId" AND m."Revision" = NEW."Revision" - 1
                           AND m."ConfiguradaEnUtc" <= NEW."ConfiguradaEnUtc";
                    END IF;
                    IF NOT coalesce(public.app_ctx_valido(), false)
                       OR NOT EXISTS (SELECT 1 FROM public."Centros" c WHERE c."TenantId" = NEW."TenantId"
                                      AND c."Id" = NEW."CentroId" AND NOT c."EstaEliminado")
                       OR (NEW."Revision" > 1 AND (previa IS NULL OR previa = pares))
                       OR cardinality(pares) > 1000 OR EXISTS (
                           SELECT 1 FROM generate_series(1, cardinality(pares), 2) AS i
                            WHERE pares[i] > pares[i+1]
                               OR (i > 1 AND (pares[i-2], pares[i-1]) >= (pares[i], pares[i+1]))
                               OR (NOT EXISTS (SELECT 1 FROM generate_series(1, cardinality(previa), 2) AS j
                                               WHERE previa[j] = pares[i] AND previa[j+1] = pares[i+1])
                                   AND (NOT EXISTS (SELECT 1 FROM public."CatalogoActividades" a WHERE a."Id" = pares[i] AND a."Activa")
                                     OR NOT EXISTS (SELECT 1 FROM public."CatalogoActividades" a WHERE a."Id" = pares[i+1] AND a."Activa"))))
                    THEN
                        RAISE EXCEPTION 'Revisa la versión, el Centro y las Actividades de la matriz.'
                            USING ERRCODE = '23514', CONSTRAINT = 'CK_MatrizConcurrenciaCentro_Vigencia';
                    END IF;
                    RETURN NEW;
                END
                $guardia$;
                REVOKE ALL ON FUNCTION public.app_proteger_matriz_concurrencia() FROM PUBLIC;
                CREATE TRIGGER "TR_MatrizConcurrenciaCentro_Vigencia" BEFORE INSERT
                    ON public."MatricesConcurrenciaCentro"
                    FOR EACH ROW EXECUTE FUNCTION public.app_proteger_matriz_concurrencia();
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
                LOCK TABLE public."MatricesConcurrenciaCentro" IN ACCESS EXCLUSIVE MODE;
                ALTER TABLE ONLY public."MatricesConcurrenciaCentro" NO FORCE ROW LEVEL SECURITY;
                DO $migracion$
                BEGIN
                    IF pg_catalog.row_security_active('public."MatricesConcurrenciaCentro"'::regclass)
                       OR EXISTS (SELECT 1 FROM public."MatricesConcurrenciaCentro") THEN
                        RAISE EXCEPTION 'No se puede acreditar que la tabla de matrices esté vacía.';
                    END IF;
                END
                $migracion$;
                DROP TRIGGER "TR_MatrizConcurrenciaCentro_Vigencia" ON public."MatricesConcurrenciaCentro";
                DROP FUNCTION public.app_proteger_matriz_concurrencia();
                """.ReplaceLineEndings("\n"));

            migrationBuilder.DropTable(
                name: "MatricesConcurrenciaCentro");
        }
    }
}
