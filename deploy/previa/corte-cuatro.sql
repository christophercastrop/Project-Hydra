-- ultima-migracion 20261230080000_PreparaCertificadoPosteriorInbound
-- Tras avanzar parcialmente solo cuentan las condiciones todavía pendientes.
-- Los recuentos se escriben en stderr de psql, dentro del registro privado.
\if :antes_fechas
SELECT * FROM comprobacion_previa.corte_cuatro()
\gset
\warn especificos :especificos pendientes :pendientes ventana :ventana
SELECT :'especificos'::bigint = 0 AND
       (NOT :'antes_sello'::boolean OR (:'pendientes'::bigint = 0 AND :'ventana'::bigint = 0)) AS propia
\gset
\else
\set propia true
\endif
