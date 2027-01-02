-- #785. Medición previa a cualquier revisión de originales, en una copia autorizada.
-- psql -X -v corte_utc=AAAA-MM-DDThh:mm:ssZ -f scripts/documentos/recuento-vencimientos-785.sql
-- Usar el primer instante en que todos los procesos ya aplicaban el vencimiento más corto.
-- El intervalo de convivencia de versiones se incluye por prudencia.
\set ON_ERROR_STOP on
BEGIN TRANSACTION ISOLATION LEVEL REPEATABLE READ READ ONLY;
SET LOCAL statement_timeout = '60s';
SET LOCAL lock_timeout = '5s';
SET LOCAL TIME ZONE 'UTC';
SET LOCAL talveg.corte_785 = :'corte_utc';

DO $control$
DECLARE
    corte text := current_setting('talveg.corte_785');
BEGIN
    IF corte !~ '^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}Z$'
       OR corte::timestamptz > transaction_timestamp() THEN
        RAISE EXCEPTION 'Indique el instante real del cambio en UTC (AAAA-MM-DDThh:mm:ssZ), sin fechas futuras.';
    END IF;
    IF pg_catalog.row_security_active('public."Documentos"'::regclass)
       OR pg_catalog.row_security_active('public."TiposDocumento"'::regclass) THEN
        RAISE EXCEPTION 'La sesión no permite verificar el total de documentos y tipos de todos los Tenants propietarios.';
    END IF;
END
$control$;

-- Una fila por Documento, sin multiplicar por asignaciones, contratos ni evidencias.
-- Se conserva incluso el que ya no tiene tipo identificable en el mismo Tenant propietario.
WITH inventario AS (
    SELECT CASE
               WHEN d."EstaEliminado" THEN 'de_baja'
               WHEN d."SustituidoEnUtc" IS NOT NULL THEN 'sustituido'
               WHEN d."EsRenuncia" THEN 'renuncia'
               ELSE 'en_uso'
           END AS estado,
           d."FechaVencimiento" AS guardada,
           t."Id" IS NULL AS falta_tipo,
           CASE WHEN t."AplicaVencimientoAutomatico" AND t."VigenciaMeses" > 0
                THEN (d."FechaEmision" + make_interval(months => t."VigenciaMeses"))::date
           END AS calculada
    FROM public."Documentos" d
    LEFT JOIN public."TiposDocumento" t
        ON t."TenantId" = d."TenantId" AND t."Id" = d."TipoDocumentoId"
    WHERE d."CreadoEnUtc" < current_setting('talveg.corte_785')::timestamptz
), comparacion AS (
    SELECT estado, guardada,
           CASE
               WHEN falta_tipo THEN 'sin_tipo'
               WHEN calculada IS NULL THEN 'sin_plazo_automatico_actual'
               WHEN guardada IS NULL THEN 'sin_fecha_guardada'
               WHEN guardada < calculada THEN 'anterior'
               WHEN guardada > calculada THEN 'posterior'
               ELSE 'coincide'
           END AS frente_al_plazo_actual
    FROM inventario
)
-- Priorizar el cotejo de los originales en uso cuya fecha aún no ha pasado.
-- «Coincide» es compatible con la regla antigua. El plazo del tipo pudo cambiar.
-- Ninguna categoría identifica la fecha escrita descartada ni autoriza a corregir datos.
SELECT current_setting('talveg.corte_785') AS corte_utc,
       (transaction_timestamp() AT TIME ZONE 'Europe/Madrid')::date AS dia_de_lectura,
       coalesce(estado, 'total') AS estado,
       coalesce(frente_al_plazo_actual, 'total') AS frente_al_plazo_actual,
       count(*) AS documentos,
       count(*) FILTER (WHERE guardada >= (transaction_timestamp() AT TIME ZONE 'Europe/Madrid')::date)
           AS con_fecha_de_hoy_o_posterior
FROM comparacion
GROUP BY GROUPING SETS ((estado, frente_al_plazo_actual), ())
ORDER BY grouping(estado), estado, frente_al_plazo_actual;

ROLLBACK;
