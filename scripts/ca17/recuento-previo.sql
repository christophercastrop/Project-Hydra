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

-- Sobre 8B. Inventario conservador para revisar los originales antes de abrir la subida. No recalcula aptitud.
-- El Tenant TCE es propietario de la evidencia. El Tenant TEC es propietario del original.
WITH fecha AS (
    SELECT (statement_timestamp() AT TIME ZONE 'Europe/Madrid')::date AS hoy
), contratos AS (
    SELECT c.*, f.hoy FROM public."ContratosAcceso" c CROSS JOIN fecha f
    WHERE NOT c."EstaEliminado" AND c."Estado" NOT IN ('Finalizado', 'Cancelado', 'Rechazado')
      AND (c."FechaFin" IS NULL OR c."FechaFin" >= f.hoy)
      AND (c."FechaCierreReal" IS NULL OR c."FechaCierreReal" >= f.hoy)
), capas AS (
    SELECT c."TenantId" AS tenant, c."Id" AS contrato, r."Id" AS requisito, r."TipoDocumentoId" AS tipo,
           r."CreadoEnUtc" AS corte_minimo,
           coalesce(hist.ambito, r."AmbitoDocumento") AS ambito
    FROM contratos c
    JOIN public."PlantillasRequisitos" p ON p."TenantId" = c."TenantId" AND p."Activa" AND NOT p."EstaEliminado"
    JOIN public."RequisitosPlantilla" r ON r."TenantId" = p."TenantId" AND r."PlantillaId" = p."Id" AND r."Activo"
    -- HistorialRequisito.ParaContrato retrocede hasta una revisión para todos o anterior al alta.
    -- La primera revisión posterior a esa barrera contiene los atributos que conserva el contrato.
    LEFT JOIN LATERAL (
        SELECT rev->>'AmbitoDocumento' AS ambito
        FROM (
            SELECT rev, pos, max(pos) FILTER (WHERE (rev->>'TambienExistentes')::boolean
                    OR c."OrdenAltaRequisitos" > (rev->>'HastaAltaInclusive')::bigint) OVER () AS barrera
            FROM jsonb_array_elements(r."HistorialEdiciones") WITH ORDINALITY AS h(rev, pos)
        ) versiones
        WHERE pos = coalesce(barrera, 0) + 1
    ) hist ON true
    WHERE (p."Tipo" = 'DeCentro' AND p."CentroId" = c."CentroId")
       OR (p."Tipo" = 'ExigenciasClienteEmpresarial' AND p."ClienteEmpresarialId" = c."ClienteEmpresarialId")
       OR p."Tipo" = 'PorPuesto'
       OR (p."Tipo" = 'PorActividad' AND EXISTS (
           SELECT 1 FROM public."ActividadesContrato" a
           WHERE a."TenantId" = c."TenantId" AND a."ContratoAccesoId" = c."Id" AND a."ActividadId" = p."ActividadId"
             AND NOT a."EstaEliminado" AND (a."CerradaEnUtc" IS NULL OR a."VigenteHasta" IS NOT NULL)
             AND (a."VigenteDesde" IS NULL OR a."VigenteDesde" <= c.hoy)
             AND (a."VigenteHasta" IS NULL OR a."VigenteHasta" >= c.hoy)))
       OR (p."Tipo" = 'PorRiesgo' AND EXISTS (
           SELECT 1 FROM public."RiesgosContrato" x
           WHERE x."TenantId" = c."TenantId" AND x."ContratoAccesoId" = c."Id" AND x."RiesgoId" = p."RiesgoId"
             AND x."Validado" AND NOT x."EstaEliminado"))
), pedidos AS (
    SELECT tenant, contrato, tipo, corte_minimo, ambito FROM capas
    UNION ALL
    SELECT p.tenant, p.contrato, eq."TipoDocumentoId", p.corte_minimo, p.ambito
    FROM capas p JOIN public."EquivalenciasDocumentales" eq
      ON eq."TenantId" = p.tenant AND eq."RequisitoId" = p.requisito AND eq."Activa" AND NOT eq."EstaEliminado"
    UNION ALL
    -- No inferir el comienzo de la cadena de inclusiones a partir del último ajuste.
    SELECT a."TenantId", a."ContratoAccesoId", a."TipoDocumentoId", NULL, a."AmbitoDocumento"
    FROM contratos c JOIN public."AjustesRequisitoContrato" a
      ON a."TenantId" = c."TenantId" AND a."ContratoAccesoId" = c."Id"
    WHERE a."Clase" = 'Incluir' AND NOT a."EstaEliminado" AND a."AnuladoEnUtc" IS NULL
      AND a."VigenteDesde" <= c.hoy AND (a."VigenteHasta" IS NULL OR a."VigenteHasta" >= c.hoy)
), candidatos AS (
    SELECT e."TenantId" AS tenant, e."Id" AS evidencia, e."ContratoAccesoId" AS contrato,
           e."TenantOrigenId" AS tec, e."DocumentoOrigenId" AS documento,
           max(CASE WHEN p.ambito = 'EspecificoCentro' THEN 2 ELSE 1 END) AS nivel,
           max(CASE WHEN p.corte_minimo IS NULL OR
               (e."ValidadaEnUtc" >= p.corte_minimo AND NOT EXISTS (
                   SELECT 1 FROM public."VeredictosInbound" v
                   WHERE v."TenantId" = e."TenantId" AND v."ContratoAccesoId" = e."ContratoAccesoId"
                     AND v."EvidenciaId" = e."Id" AND v."Estado" = 'Materializado' AND v."Tipo" = 'Validado'
                     AND v."MaterializadoEnUtc" = e."ValidadaEnUtc" AND v."RegistradoEnUtc" < p.corte_minimo
               )) THEN 1 ELSE 0 END) AS revisar
    FROM pedidos p JOIN public."EvidenciasInbound" e
      ON e."TenantId" = p.tenant AND e."ContratoAccesoId" = p.contrato AND e."TipoDocumentoId" = p.tipo
    WHERE p.ambito IN ('EspecificoCentro', 'EspecificoTce')
      AND NOT e."EstaEliminado" AND e."Estado" = 'Aceptada' AND e."ConclusionAptitud" IS DISTINCT FROM 'NoApto'
    GROUP BY e."TenantId", e."Id", e."ContratoAccesoId", e."TenantOrigenId", e."DocumentoOrigenId"
), clasificados AS (
    SELECT c.*,
           CASE WHEN d."Id" IS NULL THEN 'sin_original'
                WHEN d."DestinatarioTenantTceId" IS NULL AND d."DestinatarioCentroTceId" IS NULL THEN 'general'
                ELSE 'con_destino' END AS original
    FROM candidatos c LEFT JOIN public."Documentos" d ON d."TenantId" = c.tec AND d."Id" = c.documento
)
SELECT t."Id" AS tenant_propietario_tce,
       count(c.evidencia) AS aceptadas_candidatas,
       count(*) FILTER (WHERE c.original = 'general' AND c.revisar = 1 AND c.nivel = 1) AS general_para_tce,
       count(*) FILTER (WHERE c.original = 'general' AND c.revisar = 1 AND c.nivel = 2) AS general_para_centro,
       count(DISTINCT c.contrato) FILTER (WHERE c.original = 'general' AND c.revisar = 1) AS contratos_a_revisar,
       count(*) FILTER (WHERE c.original = 'general' AND c.revisar = 0) AS generales_anteriores_al_corte_minimo,
       count(*) FILTER (WHERE c.original = 'sin_original') AS originales_no_localizados,
       count(*) FILTER (WHERE c.original = 'con_destino') AS originales_con_destino
FROM public."Tenants" t LEFT JOIN clasificados c ON c.tenant = t."Id"
GROUP BY t."Id"
ORDER BY t."Id";

ROLLBACK;
