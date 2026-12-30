namespace CaeManager.Migrations.PostgreSQL.Migrations;

// Se conservan las dos formas de consulta (última evidencia o cadena completa). El nuevo campo va
// al final. No se crea otra vía de lectura ni se expone el identificador de un destinatario.
internal static class AmbitoOriginalAutorizadoInbound
{
    internal static string Aplicar => Proyectar(false);
    internal static string Revertir => Proyectar(true);

    private static string Proyectar(bool revertir) => PropietarioFuncionesInbound.Comprobar + "\n" + $$"""
        DO $ambito$
        DECLARE
            nombre text;
            cuerpo text;
            firma text;
            antes text;
            despues text;
            cambio record;
            vuelta boolean := {{(revertir ? "true" : "false")}};
        BEGIN
            IF vuelta AND EXISTS (SELECT 1 FROM public."Documentos" WHERE "DestinatarioTenantTceId" IS NOT NULL
                                    OR "DestinatarioCentroTceId" IS NOT NULL) THEN
                RAISE EXCEPTION 'No se puede retirar la distinción de destinatarios mientras existan específicos';
            END IF;
            FOREACH nombre IN ARRAY ARRAY['app_inbound_documentos_autorizados_v2','app_inbound_documentos_autorizados_v3'] LOOP
                firma := pg_catalog.format('public.%I(uuid)', nombre);
                SELECT pg_catalog.pg_get_functiondef(p.oid) INTO STRICT cuerpo
                  FROM pg_catalog.pg_proc p
                 WHERE p.oid = firma::regprocedure AND p.prosecdef
                   AND pg_catalog.pg_get_userbyid(p.proowner) = current_user
                   AND pg_catalog.has_function_privilege('cae_app_runtime', p.oid, 'EXECUTE');
                FOR cambio IN SELECT * FROM (VALUES
                    ('"EvidenciaAnteriorId" uuid)', '"EvidenciaAnteriorId" uuid, "AmbitoOriginal" integer)'),
                    ('FROM public."Documentos" d',
                     $destino$, CASE WHEN d."DestinatarioTenantTceId" IS NULL AND d."DestinatarioCentroTceId" IS NULL THEN 1
                            WHEN d."DestinatarioTenantTceId" = v_lector AND d."DestinatarioCentroTceId" IS NULL THEN 2
                            WHEN d."DestinatarioTenantTceId" = v_lector AND d."DestinatarioCentroTceId" = v_lec.centro_id THEN 3
                            ELSE 0 END FROM public."Documentos" d$destino$)
                ) AS cambios(anterior, nuevo) LOOP
                    antes := CASE WHEN vuelta THEN cambio.nuevo ELSE cambio.anterior END;
                    despues := CASE WHEN vuelta THEN cambio.anterior ELSE cambio.nuevo END;
                    IF pg_catalog.array_length(pg_catalog.string_to_array(cuerpo, antes), 1) IS DISTINCT FROM 2 THEN
                        RAISE EXCEPTION 'Proyección inesperada en %', firma;
                    END IF;
                    cuerpo := pg_catalog.replace(cuerpo, antes, despues);
                END LOOP;
                -- PostgreSQL exige recrear la función al cambiar RETURNS TABLE. Sin CASCADE y en la
                -- misma transacción, con el propietario comprobado y el cuerpo vigente de este corte.
                EXECUTE 'DROP FUNCTION ' || firma;
                EXECUTE cuerpo;
                EXECUTE 'REVOKE ALL ON FUNCTION ' || firma || ' FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento';
                EXECUTE 'GRANT EXECUTE ON FUNCTION ' || firma || ' TO cae_app_runtime';
            END LOOP;
        END
        $ambito$;
        """.ReplaceLineEndings("\n");
}
