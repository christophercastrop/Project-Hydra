using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations;

public partial class FijaRevisionDocumental : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DO $$
            DECLARE anteriores text;
            BEGIN
                IF NOT has_table_privilege('cae_app_soporte','public."EvidenciasInbound"','SELECT') THEN
                    RAISE EXCEPTION 'Revisar el permiso de Soporte TALVEG en EvidenciasInbound';
                END IF;
                SELECT string_agg(quote_ident(attname), ', ' ORDER BY attnum) INTO anteriores
                  FROM pg_attribute WHERE attrelid='public."EvidenciasInbound"'::regclass AND attnum>0 AND NOT attisdropped;
                REVOKE SELECT ON TABLE public."EvidenciasInbound" FROM cae_app_soporte;
                EXECUTE format('GRANT SELECT (%s) ON TABLE public."EvidenciasInbound" TO cae_app_soporte', anteriores);
            END $$;
            CREATE FUNCTION public.conserva_revision_documental() RETURNS trigger
            LANGUAGE plpgsql SECURITY INVOKER SET search_path = pg_catalog, pg_temp AS $$
            BEGIN
                IF OLD."CriteriosIncumplidos" IS DISTINCT FROM NEW."CriteriosIncumplidos"
                   OR OLD."IdentidadConfirmada" IS DISTINCT FROM NEW."IdentidadConfirmada" THEN
                    RAISE EXCEPTION 'La revisión es inmutable' USING ERRCODE = '23514';
                END IF;
                IF TG_TABLE_NAME = 'VeredictosInbound' THEN
                    IF NEW."Estado" = 'Materializado' AND NOT EXISTS (
                        SELECT FROM public."EvidenciasInbound" e
                         WHERE e."TenantId" = NEW."TenantId" AND e."Id" = NEW."EvidenciaId"
                           AND e."CriteriosIncumplidos" IS NOT DISTINCT FROM NEW."CriteriosIncumplidos"
                           AND e."IdentidadConfirmada" IS NOT DISTINCT FROM NEW."IdentidadConfirmada") THEN
                        RAISE EXCEPTION 'La evidencia debe conservar la revisión del veredicto' USING ERRCODE = '23514';
                    END IF;
                END IF;
                RETURN NEW;
            END $$;
            REVOKE ALL ON FUNCTION public.conserva_revision_documental() FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
            ALTER TABLE public."EvidenciasInbound" ADD COLUMN "CriteriosIncumplidos" integer,
                ADD COLUMN "IdentidadConfirmada" boolean,
                ADD CONSTRAINT "CK_EvidenciasInbound_Revision" CHECK (("CriteriosIncumplidos" IS NULL AND "IdentidadConfirmada" IS NULL) OR ("CriteriosIncumplidos" IS NOT NULL AND "IdentidadConfirmada" IS NOT NULL AND "CriteriosIncumplidos" BETWEEN 0 AND 255 AND (NOT "IdentidadConfirmada" OR ("CriteriosIncumplidos" & 1) <> 0)));
            CREATE TRIGGER "TR_EvidenciasInbound_Revision" BEFORE UPDATE ON public."EvidenciasInbound"
                FOR EACH ROW EXECUTE FUNCTION public.conserva_revision_documental();
            ALTER TABLE public."VeredictosInbound" ADD COLUMN "CriteriosIncumplidos" integer,
                ADD COLUMN "IdentidadConfirmada" boolean,
                ADD CONSTRAINT "CK_VeredictosInbound_Revision" CHECK (("CriteriosIncumplidos" IS NULL AND "IdentidadConfirmada" IS NULL) OR ("CriteriosIncumplidos" IS NOT NULL AND "IdentidadConfirmada" IS NOT NULL AND "CriteriosIncumplidos" BETWEEN 0 AND 255 AND ("Via" <> 'Lote' OR "CriteriosIncumplidos" = 0) AND "IdentidadConfirmada" = ("Tipo" = 'Validado' AND ("CriteriosIncumplidos" & 1) <> 0)));
            CREATE TRIGGER "TR_VeredictosInbound_Revision" BEFORE UPDATE ON public."VeredictosInbound"
                FOR EACH ROW EXECUTE FUNCTION public.conserva_revision_documental();
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            -- Cero acredita que hubo revisión sin fallos. Solo el par nulo es histórico.
            -- PostgreSQL valida todas las filas y retira estos CHECK con sus columnas.
            ALTER TABLE public."EvidenciasInbound" ADD CONSTRAINT "CK_Reversion_SinRevisionEvidencia"
                CHECK ("CriteriosIncumplidos" IS NULL AND "IdentidadConfirmada" IS NULL);
            ALTER TABLE public."VeredictosInbound" ADD CONSTRAINT "CK_Reversion_SinRevisionVeredicto"
                CHECK ("CriteriosIncumplidos" IS NULL AND "IdentidadConfirmada" IS NULL);
            DROP TRIGGER "TR_EvidenciasInbound_Revision" ON public."EvidenciasInbound";
            ALTER TABLE public."EvidenciasInbound" DROP COLUMN "CriteriosIncumplidos", DROP COLUMN "IdentidadConfirmada";
            DROP TRIGGER "TR_VeredictosInbound_Revision" ON public."VeredictosInbound";
            ALTER TABLE public."VeredictosInbound" DROP COLUMN "CriteriosIncumplidos", DROP COLUMN "IdentidadConfirmada";
            DROP FUNCTION public.conserva_revision_documental();
            REVOKE SELECT ON TABLE public."EvidenciasInbound" FROM cae_app_soporte;
            GRANT SELECT ON TABLE public."EvidenciasInbound" TO cae_app_soporte;
            """);
    }
}
