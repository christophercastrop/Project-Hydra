namespace CaeManager.Migrations.PostgreSQL;

internal static class PropietarioFuncionesInbound
{
    // Guarda de las migraciones de diciembre de 2026. No concede permisos ni cambia el rol.
    internal const string Comprobar = """
        DO $propietario$
        BEGIN
            IF NOT EXISTS (
                SELECT 1
                  FROM pg_catalog.pg_roles r
                 WHERE r.rolname = current_user AND (r.rolsuper OR r.rolbypassrls)
                   AND r.oid = (SELECT p.proowner FROM pg_catalog.pg_proc p
                                 WHERE p.oid = 'public.app_inbound_archivo_autorizado(uuid,uuid)'::regprocedure)
                   AND r.oid = (SELECT c.relowner FROM pg_catalog.pg_class c
                                 WHERE c.oid = 'public."ContratosAcceso"'::regclass)
            ) THEN
                RAISE EXCEPTION 'El migrador debe ser el propietario de las funciones Inbound y de ContratosAcceso con autoridad suficiente.'
                    USING ERRCODE = '42501';
            END IF;
        END
        $propietario$;
        """;
}
