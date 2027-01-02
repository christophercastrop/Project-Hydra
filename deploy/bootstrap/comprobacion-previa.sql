-- Instalación transitoria desde el SHA del despliegue. El inventario viene de la imagen firmada.
-- Sin contraseña. La conexión local del contenedor usa el socket de PostgreSQL.
-- Si los nombres ya existen se aborta la transacción, sin adoptar roles ajenos.
\set ON_ERROR_STOP on
BEGIN;
SET LOCAL search_path = pg_catalog, pg_temp;
SET LOCAL lock_timeout = '3s';
SET LOCAL statement_timeout = '30s';
-- Serializar con la retirada incluso si Docker pierde la conexión al confirmar.
SELECT pg_advisory_xact_lock(hashtextextended('talveg.comprobacion_previa', 0));
SELECT current_database() = 'caemanager' AND NOT pg_is_in_recovery()
       AND NOT EXISTS (SELECT FROM pg_prepared_xacts WHERE database = current_database())
       AND count(*) FILTER (WHERE "MigrationId" = '20261229010300_AnadeCorreccionEvidenciasInbound') = 1
       AND bool_and(strpos("MigrationId", ',') = 0)
       AND starts_with(:'destino' || ',', string_agg("MigrationId", ',' ORDER BY "MigrationId" COLLATE "C") || ',')
       AS compatible
FROM public."__EFMigrationsHistory"
\gset
\if :compatible
\else
DO $$
BEGIN
    RAISE EXCEPTION 'Base o historial incompatible con el despliegue';
END $$;
\endif

CREATE ROLE cae_previa LOGIN NOINHERIT NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS;
ALTER ROLE cae_previa SET default_transaction_read_only = on;
CREATE ROLE cae_recuento_previo NOLOGIN NOINHERIT NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION BYPASSRLS;
COMMENT ON ROLE cae_previa IS 'talveg.previa.corte_cuatro.v1';
COMMENT ON ROLE cae_recuento_previo IS 'talveg.previa.corte_cuatro.v1';
GRANT CONNECT ON DATABASE caemanager TO cae_previa;
GRANT USAGE ON SCHEMA public TO cae_previa, cae_recuento_previo;
GRANT SELECT ("MigrationId") ON public."__EFMigrationsHistory" TO cae_previa;

-- Solo el propietario sin LOGIN de la función puede leer estas columnas de
-- todos los Tenants propietarios. No se concede pertenencia a ese rol.
GRANT SELECT ("AmbitoDocumento") ON public."RequisitosPlantilla" TO cae_recuento_previo;
GRANT SELECT ("Clase", "AmbitoDocumento") ON public."AjustesRequisitoContrato" TO cae_recuento_previo;
GRANT SELECT ("SoloConclusionAptitud", "ConclusionAptitud", "Estado") ON public."EvidenciasInbound" TO cae_recuento_previo;
GRANT SELECT ("Tipo", "Estado") ON public."VeredictosInbound" TO cae_recuento_previo;

CREATE SCHEMA comprobacion_previa;
COMMENT ON SCHEMA comprobacion_previa IS 'talveg.previa.corte_cuatro.v1';
REVOKE ALL ON SCHEMA comprobacion_previa FROM PUBLIC;
GRANT USAGE ON SCHEMA comprobacion_previa TO cae_previa, cae_recuento_previo;
CREATE FUNCTION comprobacion_previa.corte_cuatro()
RETURNS TABLE (especificos bigint, pendientes bigint, ventana bigint)
LANGUAGE sql STABLE SECURITY DEFINER
SET search_path = pg_catalog, pg_temp
SET row_security = off
AS $$
    SELECT (SELECT count(*) FROM public."RequisitosPlantilla"
             WHERE "AmbitoDocumento" IS DISTINCT FROM 'GeneralTec')
         + (SELECT count(*) FROM public."AjustesRequisitoContrato"
             WHERE "Clase" = 'Incluir' AND "AmbitoDocumento" IS DISTINCT FROM 'GeneralTec'),
           (SELECT count(*) FROM public."EvidenciasInbound"
             WHERE "SoloConclusionAptitud"
               AND ("ConclusionAptitud" IS NULL OR "Estado" IS DISTINCT FROM 'Aceptada')),
           (SELECT count(*) FROM public."VeredictosInbound"
             WHERE "Estado" = 'EnVentana' AND "Tipo" = 'Validado');
$$;
ALTER FUNCTION comprobacion_previa.corte_cuatro() OWNER TO cae_recuento_previo;
REVOKE ALL ON FUNCTION comprobacion_previa.corte_cuatro() FROM PUBLIC;
GRANT EXECUTE ON FUNCTION comprobacion_previa.corte_cuatro() TO cae_previa;
COMMIT;
