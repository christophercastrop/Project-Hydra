BEGIN TRANSACTION ISOLATION LEVEL REPEATABLE READ READ ONLY;
SET LOCAL statement_timeout = '60s';
SET LOCAL lock_timeout = '5s';

-- Una sesión ordinaria solo vería una parte del inventario. No cambiar roles ni políticas.
DO $control$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
        RAISE EXCEPTION 'No se puede garantizar el recuento completo en esta sesión.';
    END IF;
END
$control$;

-- Ejecutar sobre 8B, antes de abrir la aportación específica. El Tenant TEC es propietario del original. Incluir también el historial.
-- No usar el nombre, las validaciones, las entregas ni los contratos para reconstruir destinatarios.
SELECT t."Id" AS tenant_propietario_tec,
       count(d."Id") AS registros,
       count(d."Id") FILTER (WHERE nullif(trim(d."ArchivoUrl"), '') IS NULL) AS sin_archivo,
       count(d."Id") FILTER (WHERE nullif(trim(d."ArchivoUrl"), '') IS NOT NULL
           AND d."DestinatarioTenantTceId" IS NULL) AS con_archivo_sin_destino_conocido,
       count(d."Id") FILTER (WHERE d."EstaEliminado") AS bajas,
       count(d."Id") FILTER (WHERE NOT d."EstaEliminado" AND d."SustituidoEnUtc" IS NOT NULL) AS sustituidos,
       count(d."Id") FILTER (WHERE NOT d."EstaEliminado" AND d."SustituidoEnUtc" IS NULL) AS en_uso,
       count(d."Id") FILTER (WHERE d."TrabajadorId" IS NOT NULL) AS de_trabajador,
       count(d."Id") FILTER (WHERE d."EmpresaId" IS NOT NULL) AS de_empresa
FROM public."Tenants" t
LEFT JOIN public."Documentos" d ON d."TenantId" = t."Id"
GROUP BY t."Id"
ORDER BY t."Id";

-- Las versiones sin Empresa elegida no pueden exponer documentos de Empresa tras EP-6.
-- Este recuento no renueva, revoca ni asigna consentimientos.
SELECT "TenantId" AS tenant_propietario_tec, "VersionTexto", count(*) AS vigentes_sin_eleccion
FROM public."ConsentimientosLecturaDocumental"
WHERE "RevocadoEnUtc" IS NULL
GROUP BY "TenantId", "VersionTexto"
ORDER BY "TenantId", "VersionTexto";

ROLLBACK;
