namespace CaeManager.Migrations.PostgreSQL.Migrations;

// Solo identificadores y expresiones constantes de las migraciones 07 y 08.
// Cada Down crea su propio esquema. Una copia aún pendiente bloquea un segundo Down.
internal static class ResguardoInbound
{
    internal static string Guardar(string esquema, string tabla, string columnas, string filtro) =>
        PropietarioFuncionesInbound.Comprobar + "\n" + $"""
        DO $aislamiento$
        BEGIN
            IF current_setting('transaction_isolation') <> 'read committed' THEN
                RAISE EXCEPTION 'El resguardo requiere READ COMMITTED.' USING ERRCODE = '25000';
            END IF;
        END
        $aislamiento$;
        LOCK TABLE public."{tabla}" IN ACCESS EXCLUSIVE MODE;
        DO $guardar$
        BEGIN
            IF EXISTS (SELECT FROM public."{tabla}" WHERE {filtro}) THEN
                CREATE SCHEMA {esquema};
                REVOKE ALL ON SCHEMA {esquema} FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
                CREATE TABLE {esquema}.copia AS
                    SELECT "TenantId", "Id", {columnas} FROM public."{tabla}" WITH NO DATA;
                ALTER TABLE {esquema}.copia ADD PRIMARY KEY ("TenantId", "Id");
                ALTER TABLE {esquema}.copia ENABLE ROW LEVEL SECURITY;
                ALTER TABLE {esquema}.copia FORCE ROW LEVEL SECURITY;
                CREATE POLICY aislamiento_tenant ON {esquema}.copia
                    USING ("TenantId" = (SELECT public.app_ctx_tenant_id()))
                    WITH CHECK ("TenantId" = (SELECT public.app_ctx_tenant_id()));
                REVOKE ALL ON TABLE {esquema}.copia FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
                INSERT INTO {esquema}.copia
                    SELECT "TenantId", "Id", {columnas} FROM public."{tabla}" WHERE {filtro};
                IF EXISTS (SELECT "TenantId", "Id", {columnas} FROM public."{tabla}" WHERE {filtro}
                           EXCEPT TABLE {esquema}.copia) THEN
                    RAISE EXCEPTION 'Resguardo incompleto de {tabla}.';
                END IF;
            END IF;
        END
        $guardar$;
        """;

    // El ADD COLUMN ya tiene el bloqueo exclusivo. Si falta una fila o cambió de identidad,
    // se aborta la subida completa y queda la copia intacta para su conciliación.
    internal static string Recuperar(string esquema, string tabla, string identidad, string primera, string segunda,
        string preparar = "") => $"""
        DO $recuperar$
        BEGIN
            IF to_regnamespace('{esquema}') IS NOT NULL THEN
                IF NOT EXISTS (
                    SELECT FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
                     WHERE n.nspname = '{esquema}' AND c.relname = 'copia' AND c.relkind = 'r'
                       AND pg_catalog.pg_get_userbyid(n.nspowner) = current_user AND c.relowner = n.nspowner
                       AND c.relrowsecurity AND c.relforcerowsecurity) THEN
                    RAISE EXCEPTION 'Resguardo no reconocido de {tabla}.';
                END IF;
                {preparar}
                UPDATE public."{tabla}" t
                   SET "{primera}" = r."{primera}", "{segunda}" = r."{segunda}"
                  FROM {esquema}.copia r
                 WHERE t."TenantId" = r."TenantId" AND t."Id" = r."Id" AND {identidad};
                IF EXISTS (SELECT FROM {esquema}.copia r WHERE NOT EXISTS (
                    SELECT FROM public."{tabla}" t
                     WHERE t."TenantId" = r."TenantId" AND t."Id" = r."Id" AND {identidad}
                       AND t."{primera}" IS NOT DISTINCT FROM r."{primera}"
                       AND t."{segunda}" IS NOT DISTINCT FROM r."{segunda}")) THEN
                    RAISE EXCEPTION 'Recuperación incompleta de {tabla}.';
                END IF;
                EXECUTE format('ALTER SCHEMA {esquema} RENAME TO %I', '{esquema}_recuperado_' || pg_current_xact_id()::text);
            END IF;
        END
        $recuperar$;
        """;
}
