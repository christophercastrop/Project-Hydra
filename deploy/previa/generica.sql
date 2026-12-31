-- El inventario ordenado procede de la etiqueta de la imagen firmada.
-- Exigir un prefijo completo también rechaza huecos e historias divergentes.
WITH historia AS (
    SELECT string_agg("MigrationId", ',' ORDER BY "MigrationId" COLLATE "C") AS aplicada,
           bool_and(strpos("MigrationId", ',') = 0) AS ids_validos
    FROM public."__EFMigrationsHistory"
), lectores AS (
    SELECT oid FROM pg_roles WHERE rolname IN ('cae_previa', 'cae_recuento_previo')
), esquemas AS (
    -- Solo esquemas de aplicación. Las vistas del sistema como pg_settings
    -- permiten ajustar parámetros de la propia sesión.
    SELECT oid FROM pg_namespace WHERE nspname !~ '^pg_' AND nspname <> 'information_schema'
)
SELECT current_database() = 'caemanager'
       AND session_user = 'cae_previa' AND current_user = session_user
       AND current_setting('transaction_read_only') = 'on'
       AND NOT pg_is_in_recovery()
       AND NOT EXISTS (SELECT FROM pg_prepared_xacts WHERE database = current_database())
       AND NOT EXISTS (SELECT FROM pg_auth_members WHERE member = r.oid)
       AND NOT (r.rolsuper OR r.rolbypassrls OR r.rolcreatedb OR r.rolcreaterole OR r.rolreplication)
       -- Comprobar también al propietario de la función SECURITY DEFINER.
       -- USAGE de una secuencia basta para avanzar su valor con nextval.
       -- Solo la instalación marcada de historial admite un único lector.
       -- La igualdad se vuelve a exigir en la instantánea del propio lector.
       AND CASE WHEN :'solo_historia'::boolean THEN
               (SELECT count(*) FROM lectores) = 1
               AND shobj_description(r.oid, 'pg_authid') = 'talveg.previa.historia.v1'
               AND to_regnamespace('comprobacion_previa') IS NULL
               AND aplicada = :'destino'
           ELSE (SELECT count(*) FROM lectores) = 2
               AND shobj_description(r.oid, 'pg_authid') = 'talveg.previa.corte_cuatro.v1'
           END
       AND NOT EXISTS (SELECT FROM lectores l
                       WHERE has_database_privilege(l.oid, current_database(), 'CREATE'))
       AND NOT EXISTS (SELECT FROM lectores l CROSS JOIN esquemas n
                       WHERE has_schema_privilege(l.oid, n.oid, 'CREATE'))
       AND NOT EXISTS (
           SELECT FROM lectores l CROSS JOIN pg_class c JOIN esquemas n ON n.oid = c.relnamespace
           WHERE c.relkind IN ('r','p','v','m','f')
             AND (has_table_privilege(l.oid, c.oid, 'INSERT, UPDATE, DELETE, TRUNCATE')
                  OR has_any_column_privilege(l.oid, c.oid, 'INSERT, UPDATE')))
       AND NOT EXISTS (
           SELECT FROM lectores l CROSS JOIN pg_class c JOIN esquemas n ON n.oid = c.relnamespace
           WHERE CASE WHEN c.relkind = 'S' THEN has_sequence_privilege(l.oid, c.oid, 'USAGE, UPDATE')
                      ELSE false END)
       AND ids_validos
       AND aplicada IS NOT NULL AND aplicada <> ''
       AND starts_with(:'destino' || ',', aplicada || ',') AS generica,
       aplicada IS DISTINCT FROM :'destino' AS avanza,
       NOT EXISTS (SELECT FROM public."__EFMigrationsHistory"
                    WHERE "MigrationId" = '20261229010347_AnadeFechasDeRequisitoPlantilla') AS antes_fechas,
       NOT EXISTS (SELECT FROM public."__EFMigrationsHistory"
                    WHERE "MigrationId" = '20261229010335_AnadeSelloYControlDeAusenciaInbound') AS antes_sello
FROM historia CROSS JOIN pg_roles r WHERE r.rolname = session_user
\gset
