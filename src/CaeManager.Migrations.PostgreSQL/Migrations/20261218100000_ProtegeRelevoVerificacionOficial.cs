using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    public partial class ProtegeRelevoVerificacionOficial : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "ResolucionConControl",
                table: "RevisionesIaDocumento",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            // NOT VALID conserva las verificaciones históricas. El reemplazo de la ranura
            // antigua falla entero antes de que pueda dar por completado el análisis.
            migrationBuilder.Sql("""
                ALTER TABLE public."VerificacionesDocumentoOficial"
                    ADD CONSTRAINT "CK_VerificacionOficial_ExigeHuella"
                    CHECK ("HuellaOriginalSha256" IS NOT NULL AND "HuellaOriginalSha256" ~ '^[0-9a-f]{64}$') NOT VALID;

                CREATE FUNCTION public.comprobar_resolucion_revision_ia() RETURNS trigger
                LANGUAGE plpgsql AS $$
                BEGIN
                    -- Solo el modelo con control de concurrencia escribe la marca junto con
                    -- Resuelta. Tampoco se admite una segunda resolución desde la ranura antigua.
                    IF OLD."Resuelta" OR NOT NEW."ResolucionConControl" THEN
                        RAISE EXCEPTION 'La revisión exige una lectura actualizada.'
                            USING ERRCODE = '23514', CONSTRAINT = 'CK_RevisionIa_ResolucionConControl';
                    END IF;
                    RETURN NEW;
                END;
                $$;

                CREATE TRIGGER comprobar_resolucion_revision_ia
                    BEFORE UPDATE OF "Resuelta" ON public."RevisionesIaDocumento"
                    FOR EACH ROW WHEN (NEW."Resuelta")
                    EXECUTE FUNCTION public.comprobar_resolucion_revision_ia();
                """);
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP TRIGGER comprobar_resolucion_revision_ia ON public."RevisionesIaDocumento";
                DROP FUNCTION public.comprobar_resolucion_revision_ia();
                ALTER TABLE public."VerificacionesDocumentoOficial"
                    DROP CONSTRAINT "CK_VerificacionOficial_ExigeHuella";
                """);
            migrationBuilder.DropColumn(name: "ResolucionConControl", table: "RevisionesIaDocumento");
        }
    }
}
