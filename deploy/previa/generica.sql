-- El inventario ordenado procede de la etiqueta de la imagen firmada.
-- Exigir un prefijo completo también rechaza huecos e historias divergentes.
WITH historia AS (
    SELECT string_agg("MigrationId", ',' ORDER BY "MigrationId" COLLATE "C") AS aplicada
    FROM public."__EFMigrationsHistory"
)
SELECT current_database() = 'caemanager'
       AND session_user = 'cae_previa' AND current_user = session_user
       AND current_setting('transaction_read_only') = 'on'
       AND NOT pg_is_in_recovery()
       AND NOT EXISTS (SELECT FROM pg_prepared_xacts WHERE database = current_database())
       AND NOT EXISTS (SELECT FROM pg_auth_members WHERE member = r.oid)
       AND NOT (r.rolsuper OR r.rolbypassrls OR r.rolcreatedb OR r.rolcreaterole OR r.rolreplication)
       AND NOT has_schema_privilege('public', 'CREATE')
       AND NOT EXISTS (
           SELECT FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
           WHERE n.nspname = 'public' AND c.relkind IN ('r','p','v','m','f')
             AND (has_table_privilege(c.oid, 'INSERT, UPDATE, DELETE, TRUNCATE')
                  OR has_any_column_privilege(c.oid, 'INSERT, UPDATE')))
       AND aplicada IS NOT NULL AND aplicada <> ''
       AND starts_with(:'destino' || ',', aplicada || ',') AS generica,
       aplicada IS DISTINCT FROM :'destino' AS avanza,
       NOT EXISTS (SELECT FROM public."__EFMigrationsHistory"
                    WHERE "MigrationId" = '20261229010347_AnadeFechasDeRequisitoPlantilla') AS antes_fechas,
       NOT EXISTS (SELECT FROM public."__EFMigrationsHistory"
                    WHERE "MigrationId" = '20261229010335_AnadeSelloYControlDeAusenciaInbound') AS antes_sello
FROM historia CROSS JOIN pg_roles r WHERE r.rolname = session_user
\gset
