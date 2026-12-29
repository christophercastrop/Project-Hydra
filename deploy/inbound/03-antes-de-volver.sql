BEGIN ISOLATION LEVEL REPEATABLE READ READ ONLY;
SET LOCAL search_path = pg_catalog, pg_temp;
SET LOCAL lock_timeout = '3s';
SET LOCAL statement_timeout = '60s';
SET LOCAL row_security = on;
DO $control$
BEGIN
    IF NOT EXISTS (SELECT FROM pg_roles WHERE rolname = current_user AND (rolsuper OR rolbypassrls))
       OR NOT EXISTS (SELECT FROM public."__EFMigrationsHistory" WHERE "MigrationId" = '20261229010244_AnadeLecturaIndicePendientesInbound')
       OR (SELECT max("MigrationId") FROM public."__EFMigrationsHistory") IS DISTINCT FROM '20261229010300_AnadeCorreccionEvidenciasInbound' THEN
        RAISE EXCEPTION 'Esquema inesperado o sin visibilidad de todos los Tenants propietarios.';
    END IF;
    IF EXISTS (SELECT FROM public."AccesosLecturaInbound"
                WHERE "UsuarioId" IS NULL OR "Tipo" IN ('IndicePendientes', 'EntregasSinDecidir')) THEN
        RAISE EXCEPTION '03 impide volver con trazas de sistema.' USING ERRCODE = 'P0301';
    END IF;
    -- El destino anterior a G4-02 tampoco sabe interpretar una corrección en curso.
    IF NOT EXISTS (SELECT FROM pg_trigger WHERE tgrelid = 'public."EvidenciasInbound"'::regclass
                      AND tgname = 'TR_EvidenciasInbound_04' AND tgenabled IN ('O','A')
                      AND tgfoid = 'public.evidencia_inbound_04_cerrada()'::regprocedure)
       OR EXISTS (SELECT FROM public."EvidenciasInbound"
                   WHERE "CorrigeEvidenciaId" IS NOT NULL OR ("SoloConclusionAptitud"
                       AND ("ConclusionAptitud" IS NULL OR "Estado" IS DISTINCT FROM 'Aceptada'))) THEN
        RAISE EXCEPTION '04 exige mantener el lector de correcciones.' USING ERRCODE = 'P0401';
    END IF;
END
$control$;
ROLLBACK;
