using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations;

public partial class ConservaDudaDePropiaActividad : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            ALTER TABLE public."ContratosAcceso" ADD CONSTRAINT "CK_ContratosAcceso_ActivoSinDuda" CHECK ("Estado" <> 'Activo' OR "PropiaActividad" IS DISTINCT FROM 'NoLoSe');
            -- El ALTER conserva el bloqueo hasta el final de la transacción. Antes del relevo se
            -- podía suspender con duda. Después no se puede reanudar ni editar esa fila por separado.
            DO $previos$
            BEGIN
                IF EXISTS (SELECT FROM public."ContratosAcceso"
                           WHERE "Estado" = 'Suspendido' AND "PropiaActividad" = 'NoLoSe'
                             AND NOT "EstaEliminado" AND "FechaCierreReal" IS NULL) THEN
                    RAISE EXCEPTION 'Quedan contratos suspendidos con duda de propia actividad. Revisarlos antes del relevo.'
                        USING ERRCODE = '23514';
                END IF;
            END $previos$;
            CREATE FUNCTION public.conserva_duda_actividad() RETURNS trigger
            LANGUAGE plpgsql SECURITY INVOKER SET search_path = pg_catalog, pg_temp AS $$
            BEGIN
                IF OLD."PropiaActividad"='NoLoSe' AND NEW."PropiaActividad" IS NULL THEN
                    RAISE EXCEPTION 'Debe resolver la duda de propia actividad' USING ERRCODE='23514';
                END IF;
                RETURN NEW;
            END $$;
            REVOKE ALL ON FUNCTION public.conserva_duda_actividad() FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
            CREATE TRIGGER "TR_ContratosAcceso_ConservaDuda" BEFORE UPDATE OF "PropiaActividad" ON public."ContratosAcceso"
                FOR EACH ROW EXECUTE FUNCTION public.conserva_duda_actividad();
            -- La decisión ya ha exigido autoridad y bloqueado el contrato mediante FOR NO KEY UPDATE.
            DO $cambio$
            DECLARE
                cuerpo text;
                previo text;
                origen text;
                destino text;
            BEGIN
                SELECT pg_catalog.pg_get_functiondef(p.oid) INTO STRICT cuerpo
                  FROM pg_catalog.pg_proc p
                 WHERE p.oid = 'public.app_inbound_tec_decidir_contrato(uuid,boolean)'::regprocedure
                   AND pg_catalog.pg_get_userbyid(p.proowner) = current_user AND p.prosecdef;
                origen := $antes$UPDATE public."ContratosAcceso" c$antes$;
                destino := $despues$IF p_aceptar AND EXISTS (
                    SELECT FROM public."ContratosAcceso" d
                     WHERE d."Id" = p_contrato AND d."TenantContratistaId" = v_tec AND d."PropiaActividad" = 'NoLoSe') THEN
                    RETURN 'PropiaActividadPendiente';
                END IF;
                UPDATE public."ContratosAcceso" c$despues$;
                previo := cuerpo;
                cuerpo := replace(cuerpo, origen, destino);
                IF cuerpo = previo OR length(cuerpo) - length(previo) <> length(destino) - length(origen) THEN
                    RAISE EXCEPTION 'Definición inesperada en public.app_inbound_tec_decidir_contrato(uuid,boolean), paso 1';
                END IF;
                EXECUTE cuerpo;
            END $cambio$;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DO $cambio$
            DECLARE
                cuerpo text;
                previo text;
                origen text;
                destino text;
            BEGIN
                SELECT pg_catalog.pg_get_functiondef(p.oid) INTO STRICT cuerpo
                  FROM pg_catalog.pg_proc p
                 WHERE p.oid = 'public.app_inbound_tec_decidir_contrato(uuid,boolean)'::regprocedure
                   AND pg_catalog.pg_get_userbyid(p.proowner) = current_user AND p.prosecdef;
                origen := $antes$IF p_aceptar AND EXISTS (
                    SELECT FROM public."ContratosAcceso" d
                     WHERE d."Id" = p_contrato AND d."TenantContratistaId" = v_tec AND d."PropiaActividad" = 'NoLoSe') THEN
                    RETURN 'PropiaActividadPendiente';
                END IF;
                UPDATE public."ContratosAcceso" c$antes$;
                destino := $despues$UPDATE public."ContratosAcceso" c$despues$;
                previo := cuerpo;
                cuerpo := replace(cuerpo, origen, destino);
                IF cuerpo = previo OR length(cuerpo) - length(previo) <> length(destino) - length(origen) THEN
                    RAISE EXCEPTION 'Definición inesperada en public.app_inbound_tec_decidir_contrato(uuid,boolean), paso 1';
                END IF;
                EXECUTE cuerpo;
            END $cambio$;
            DROP TRIGGER "TR_ContratosAcceso_ConservaDuda" ON public."ContratosAcceso";
            DROP FUNCTION public.conserva_duda_actividad();
            ALTER TABLE public."ContratosAcceso" DROP CONSTRAINT "CK_ContratosAcceso_ActivoSinDuda";
            """);
    }
}
