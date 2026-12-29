BEGIN ISOLATION LEVEL REPEATABLE READ READ ONLY;
SET LOCAL search_path = pg_catalog, pg_temp;
SET LOCAL lock_timeout = '3s';
SET LOCAL statement_timeout = '60s';
SET LOCAL row_security = on;
DO $control$
BEGIN
    IF NOT EXISTS (SELECT FROM pg_roles WHERE rolname = current_user AND (rolsuper OR rolbypassrls))
       OR NOT EXISTS (SELECT FROM public."__EFMigrationsHistory" WHERE "MigrationId" = '20261229010347_AnadeFechasDeRequisitoPlantilla')
       OR (SELECT max("MigrationId") FROM public."__EFMigrationsHistory") IS DISTINCT FROM '20261229010405_AnadeDestinatarioDocumentoInbound' THEN
        RAISE EXCEPTION 'Esquema inesperado o sin visibilidad de todos los Tenants propietarios.';
    END IF;
    -- Sobreaproximación por Tenant propietario. No acotar por contrato, tipo, vigencia
    -- o baja: una equivalencia o una conclusión en otro contrato también puede decidir.
    IF EXISTS (SELECT FROM public."EvidenciasInbound" WHERE "ConclusionAptitud" = 'NoApto')
       OR EXISTS (SELECT FROM public."VeredictosInbound" WHERE "Estado" = 'EnVentana')
       OR EXISTS (
           SELECT FROM public."EvidenciasInbound" e
            WHERE e."Estado" = 'Aceptada' AND (
                EXISTS (SELECT FROM public."RequisitosPlantilla" r WHERE r."TenantId" = e."TenantId"
                         AND r."AmbitoDocumento" IS DISTINCT FROM 'GeneralTec')
                OR EXISTS (SELECT FROM public."AjustesRequisitoContrato" a WHERE a."TenantId" = e."TenantId"
                            AND a."Clase" = 'Incluir' AND a."AmbitoDocumento" IS DISTINCT FROM 'GeneralTec')
            )
       ) THEN
        RAISE EXCEPTION '08 no permite acreditar la misma decisión de acceso antes de CA-16.' USING ERRCODE = 'P0801';
    END IF;
END
$control$;
ROLLBACK;
