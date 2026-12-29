BEGIN;
SET LOCAL search_path = pg_catalog, pg_temp;
SET LOCAL lock_timeout = '3s';
SET LOCAL statement_timeout = '60s';
LOCK TABLE public."EvidenciasInbound" IN ACCESS EXCLUSIVE MODE;
DO $control$
BEGIN
    IF NOT EXISTS (SELECT FROM public."__EFMigrationsHistory"
                    WHERE "MigrationId" = '20261229010300_AnadeCorreccionEvidenciasInbound')
       OR to_regprocedure('public.app_inbound_tce_asignaciones_confirmadas_para_cupo(uuid,uuid,uuid)') IS NULL
       OR (SELECT count(*) FROM pg_trigger
            WHERE tgrelid = 'public."EvidenciasInbound"'::regclass
              AND tgname IN ('TR_EvidenciasInbound_Correccion', 'TR_EvidenciasInbound_Corregida')
              AND tgenabled IN ('O','A') AND tgfoid = 'public.evidencia_inbound_correccion()'::regprocedure) <> 2 THEN
        RAISE EXCEPTION 'Se requiere 04A con las dos protecciones de corrección y lectura de cupo.';
    END IF;
END
$control$;
CREATE TRIGGER "TR_EvidenciasInbound_04"
    BEFORE INSERT OR UPDATE ON public."EvidenciasInbound" FOR EACH ROW
    EXECUTE FUNCTION public.evidencia_inbound_04_cerrada();
COMMIT;
