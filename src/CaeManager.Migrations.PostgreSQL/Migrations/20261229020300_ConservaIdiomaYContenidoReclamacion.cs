using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations;

public partial class ConservaIdiomaYContenidoReclamacion : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DO $$
            BEGIN
                IF NOT has_table_privilege('cae_app_soporte','public."EnviosReclamacion"','SELECT') THEN
                    RAISE EXCEPTION 'Revisar el permiso previo de Soporte TALVEG sobre EnviosReclamacion';
                END IF;
            END $$;
            REVOKE SELECT ON TABLE public."EnviosReclamacion" FROM cae_app_soporte;
            GRANT SELECT ("Id", "ConversacionId", "Huella", "IniciadoEnUtc", "ReclamacionDocumentalId",
                "TenantId", "UsuarioId", "Version", "Entregados", "EntregadosEnCopia") ON TABLE public."EnviosReclamacion" TO cae_app_soporte;
            ALTER TABLE public."ContactosAgenda" ADD COLUMN "Idioma" integer NOT NULL DEFAULT 0;
            ALTER TABLE public."EnviosReclamacion" ADD COLUMN "ContenidoInicialProtegido" text;
            -- La versión anterior puede completar un reintento sin conocer la columna nueva.
            CREATE FUNCTION public.limpia_contenido_reclamacion_registrada() RETURNS trigger
            LANGUAGE plpgsql SECURITY INVOKER SET search_path = pg_catalog, pg_temp AS $$
            BEGIN
                NEW."ContenidoInicialProtegido" := NULL;
                RETURN NEW;
            END $$;
            REVOKE ALL ON FUNCTION public.limpia_contenido_reclamacion_registrada()
                FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
            CREATE TRIGGER "TR_EnviosReclamacion_LimpiaContenido" BEFORE UPDATE OF "ReclamacionDocumentalId"
                ON public."EnviosReclamacion" FOR EACH ROW
                WHEN (NEW."ReclamacionDocumentalId" IS NOT NULL AND NEW."ContenidoInicialProtegido" IS NOT NULL)
                EXECUTE FUNCTION public.limpia_contenido_reclamacion_registrada();
            DO $$
            BEGIN
                IF has_column_privilege('cae_app_soporte','public."EnviosReclamacion"','ContenidoInicialProtegido','SELECT') THEN
                    RAISE EXCEPTION 'Revisar permisos heredados de Soporte TALVEG';
                END IF;
            END $$;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // RegistroEnvioReclamacionService reanuda el envío con el contenido original
        // durante 24 horas, aunque haya cambiado el idioma de la agenda.
        migrationBuilder.Sql("""
            LOCK TABLE public."EnviosReclamacion" IN ACCESS EXCLUSIVE MODE;
            DO $reintentos$
            BEGIN
                IF pg_catalog.current_setting('transaction_isolation') <> 'read committed' THEN
                    RAISE EXCEPTION 'La reversión requiere READ COMMITTED.' USING ERRCODE = '25000';
                END IF;
                IF pg_catalog.row_security_active('public."EnviosReclamacion"'::regclass) THEN
                    RAISE EXCEPTION 'El migrador debe ver todos los Tenants propietarios.' USING ERRCODE = '42501';
                END IF;
                IF EXISTS (SELECT FROM public."EnviosReclamacion"
                           WHERE "ReclamacionDocumentalId" IS NULL AND "ContenidoInicialProtegido" IS NOT NULL
                             AND "IniciadoEnUtc" >= CURRENT_TIMESTAMP - INTERVAL '24 hours') THEN
                    RAISE EXCEPTION 'Hay reclamaciones con contenido inicial en la ventana de reintento de 24 horas.'
                        USING ERRCODE = '23514';
                END IF;
            END $reintentos$;
            DROP TRIGGER "TR_EnviosReclamacion_LimpiaContenido" ON public."EnviosReclamacion";
            DROP FUNCTION public.limpia_contenido_reclamacion_registrada();
            ALTER TABLE public."EnviosReclamacion" DROP COLUMN "ContenidoInicialProtegido";
            ALTER TABLE public."ContactosAgenda" DROP COLUMN "Idioma";
            REVOKE SELECT ("Id", "ConversacionId", "Huella", "IniciadoEnUtc", "ReclamacionDocumentalId",
                "TenantId", "UsuarioId", "Version", "Entregados", "EntregadosEnCopia") ON TABLE public."EnviosReclamacion" FROM cae_app_soporte;
            GRANT SELECT ON TABLE public."EnviosReclamacion" TO cae_app_soporte;
            """);
    }
}
