using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations;

public partial class NormalizaIdentidadYProyectaRetirada : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(PropietarioFuncionesInbound.Comprobar);
        migrationBuilder.Sql("""
            DO $cambio$
            DECLARE
                cuerpo text;
                previo text;
                origen text;
                destino text;
            BEGIN
                SELECT pg_catalog.pg_get_functiondef(p.oid) INTO STRICT cuerpo
                  FROM pg_catalog.pg_proc p
                 WHERE p.oid = 'public.app_inbound_tce_corregir_trabajador(uuid,uuid,uuid,text,text,text,text,uuid[],uuid[],text,uuid)'::regprocedure
                   AND pg_catalog.pg_get_userbyid(p.proowner) = current_user AND p.prosecdef;
                origen := $antes$v_cambia_dni := v_actual."Dni" IS DISTINCT FROM p_dni;$antes$;
                destino := $despues$v_cambia_dni := pg_catalog.regexp_replace(     NULLIF(pg_catalog.upper(pg_catalog.translate(v_actual."Dni",         E'.- \t\n\u000B\f\r\u0085\u00A0\u1680\u2000\u2001\u2002\u2003\u2004\u2005\u2006\u2007\u2008\u2009\u200A\u2028\u2029\u202F\u205F\u3000',         '') COLLATE "C"), ''),     '^([0-9]{7}[A-Z])$', E'0\\1') IS DISTINCT FROM pg_catalog.regexp_replace(     NULLIF(pg_catalog.upper(pg_catalog.translate(p_dni,         E'.- \t\n\u000B\f\r\u0085\u00A0\u1680\u2000\u2001\u2002\u2003\u2004\u2005\u2006\u2007\u2008\u2009\u200A\u2028\u2029\u202F\u205F\u3000',         '') COLLATE "C"), ''),     '^([0-9]{7}[A-Z])$', E'0\\1');$despues$;
                previo := cuerpo;
                cuerpo := replace(cuerpo, origen, destino);
                IF cuerpo = previo OR length(cuerpo) - length(previo) <> length(destino) - length(origen) THEN
                    RAISE EXCEPTION 'Definición inesperada en public.app_inbound_tce_corregir_trabajador(uuid,uuid,uuid,text,text,text,text,uuid[],uuid[],text,uuid), paso 1';
                END IF;
                origen := $antes$"Dni" = p_dni, "Puesto"$antes$;
                destino := $despues$"Dni" = CASE WHEN v_cambia_dni THEN p_dni ELSE t."Dni" END, "Puesto"$despues$;
                previo := cuerpo;
                cuerpo := replace(cuerpo, origen, destino);
                IF cuerpo = previo OR length(cuerpo) - length(previo) <> length(destino) - length(origen) THEN
                    RAISE EXCEPTION 'Definición inesperada en public.app_inbound_tce_corregir_trabajador(uuid,uuid,uuid,text,text,text,text,uuid[],uuid[],text,uuid), paso 2';
                END IF;
                EXECUTE cuerpo;
            END $cambio$;
            DO $cambio$
            DECLARE
                cuerpo text;
                previo text;
                origen text;
                destino text;
            BEGIN
                SELECT pg_catalog.pg_get_functiondef(p.oid) INTO STRICT cuerpo
                  FROM pg_catalog.pg_proc p
                 WHERE p.oid = 'public.app_inbound_tce_trabajadores_del_contrato(uuid,uuid)'::regprocedure
                   AND pg_catalog.pg_get_userbyid(p.proowner) = current_user AND p.prosecdef;
                origen := $antes$"Corregible" boolean)$antes$;
                destino := $despues$"Corregible" boolean, "Retirada" boolean)$despues$;
                previo := cuerpo;
                cuerpo := replace(cuerpo, origen, destino);
                IF cuerpo = previo OR length(cuerpo) - length(previo) <> length(destino) - length(origen) THEN
                    RAISE EXCEPTION 'Definición inesperada en public.app_inbound_tce_trabajadores_del_contrato(uuid,uuid), paso 1';
                END IF;
                origen := $antes$END, f.corregible$antes$;
                destino := $despues$END, f.corregible, f.retirada$despues$;
                previo := cuerpo;
                cuerpo := replace(cuerpo, origen, destino);
                IF cuerpo = previo OR length(cuerpo) - length(previo) <> length(destino) - length(origen) THEN
                    RAISE EXCEPTION 'Definición inesperada en public.app_inbound_tce_trabajadores_del_contrato(uuid,uuid), paso 2';
                END IF;
                origen := $antes$IS NOT NULL AS corregible$antes$;
                destino := $despues$IS NOT NULL AS corregible, a."RetiradaEnUtc" IS NOT NULL AS retirada$despues$;
                previo := cuerpo;
                cuerpo := replace(cuerpo, origen, destino);
                IF cuerpo = previo OR length(cuerpo) - length(previo) <> length(destino) - length(origen) THEN
                    RAISE EXCEPTION 'Definición inesperada en public.app_inbound_tce_trabajadores_del_contrato(uuid,uuid), paso 3';
                END IF;
                origen := $antes$al."TrabajadorId", NULL, NULL, NULL, NULL, true$antes$;
                destino := $despues$al."TrabajadorId", NULL, NULL, NULL, NULL, true, false$despues$;
                previo := cuerpo;
                cuerpo := replace(cuerpo, origen, destino);
                IF cuerpo = previo OR length(cuerpo) - length(previo) <> length(destino) - length(origen) THEN
                    RAISE EXCEPTION 'Definición inesperada en public.app_inbound_tce_trabajadores_del_contrato(uuid,uuid), paso 4';
                END IF;
                IF NOT has_function_privilege('cae_app_runtime','public.app_inbound_tce_trabajadores_del_contrato(uuid,uuid)','EXECUTE') THEN
                    RAISE EXCEPTION 'Revisar el permiso previo de ejecución en public.app_inbound_tce_trabajadores_del_contrato(uuid,uuid)';
                END IF;
                DROP FUNCTION public.app_inbound_tce_trabajadores_del_contrato(uuid,uuid);
                EXECUTE cuerpo;
            END $cambio$;
            REVOKE ALL ON FUNCTION public.app_inbound_tce_trabajadores_del_contrato(uuid,uuid) FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;
            GRANT EXECUTE ON FUNCTION public.app_inbound_tce_trabajadores_del_contrato(uuid,uuid) TO cae_app_runtime;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(PropietarioFuncionesInbound.Comprobar);
        migrationBuilder.Sql("""
            DO $cambio$
            DECLARE
                cuerpo text;
                previo text;
                origen text;
                destino text;
            BEGIN
                SELECT pg_catalog.pg_get_functiondef(p.oid) INTO STRICT cuerpo
                  FROM pg_catalog.pg_proc p
                 WHERE p.oid = 'public.app_inbound_tce_corregir_trabajador(uuid,uuid,uuid,text,text,text,text,uuid[],uuid[],text,uuid)'::regprocedure
                   AND pg_catalog.pg_get_userbyid(p.proowner) = current_user AND p.prosecdef;
                origen := $antes$"Dni" = CASE WHEN v_cambia_dni THEN p_dni ELSE t."Dni" END, "Puesto"$antes$;
                destino := $despues$"Dni" = p_dni, "Puesto"$despues$;
                previo := cuerpo;
                cuerpo := replace(cuerpo, origen, destino);
                IF cuerpo = previo OR length(cuerpo) - length(previo) <> length(destino) - length(origen) THEN
                    RAISE EXCEPTION 'Definición inesperada en public.app_inbound_tce_corregir_trabajador(uuid,uuid,uuid,text,text,text,text,uuid[],uuid[],text,uuid), paso 1';
                END IF;
                origen := $antes$v_cambia_dni := pg_catalog.regexp_replace(     NULLIF(pg_catalog.upper(pg_catalog.translate(v_actual."Dni",         E'.- \t\n\u000B\f\r\u0085\u00A0\u1680\u2000\u2001\u2002\u2003\u2004\u2005\u2006\u2007\u2008\u2009\u200A\u2028\u2029\u202F\u205F\u3000',         '') COLLATE "C"), ''),     '^([0-9]{7}[A-Z])$', E'0\\1') IS DISTINCT FROM pg_catalog.regexp_replace(     NULLIF(pg_catalog.upper(pg_catalog.translate(p_dni,         E'.- \t\n\u000B\f\r\u0085\u00A0\u1680\u2000\u2001\u2002\u2003\u2004\u2005\u2006\u2007\u2008\u2009\u200A\u2028\u2029\u202F\u205F\u3000',         '') COLLATE "C"), ''),     '^([0-9]{7}[A-Z])$', E'0\\1');$antes$;
                destino := $despues$v_cambia_dni := v_actual."Dni" IS DISTINCT FROM p_dni;$despues$;
                previo := cuerpo;
                cuerpo := replace(cuerpo, origen, destino);
                IF cuerpo = previo OR length(cuerpo) - length(previo) <> length(destino) - length(origen) THEN
                    RAISE EXCEPTION 'Definición inesperada en public.app_inbound_tce_corregir_trabajador(uuid,uuid,uuid,text,text,text,text,uuid[],uuid[],text,uuid), paso 2';
                END IF;
                EXECUTE cuerpo;
            END $cambio$;
            DO $cambio$
            DECLARE
                cuerpo text;
                previo text;
                origen text;
                destino text;
            BEGIN
                SELECT pg_catalog.pg_get_functiondef(p.oid) INTO STRICT cuerpo
                  FROM pg_catalog.pg_proc p
                 WHERE p.oid = 'public.app_inbound_tce_trabajadores_del_contrato(uuid,uuid)'::regprocedure
                   AND pg_catalog.pg_get_userbyid(p.proowner) = current_user AND p.prosecdef;
                origen := $antes$al."TrabajadorId", NULL, NULL, NULL, NULL, true, false$antes$;
                destino := $despues$al."TrabajadorId", NULL, NULL, NULL, NULL, true$despues$;
                previo := cuerpo;
                cuerpo := replace(cuerpo, origen, destino);
                IF cuerpo = previo OR length(cuerpo) - length(previo) <> length(destino) - length(origen) THEN
                    RAISE EXCEPTION 'Definición inesperada en public.app_inbound_tce_trabajadores_del_contrato(uuid,uuid), paso 1';
                END IF;
                origen := $antes$IS NOT NULL AS corregible, a."RetiradaEnUtc" IS NOT NULL AS retirada$antes$;
                destino := $despues$IS NOT NULL AS corregible$despues$;
                previo := cuerpo;
                cuerpo := replace(cuerpo, origen, destino);
                IF cuerpo = previo OR length(cuerpo) - length(previo) <> length(destino) - length(origen) THEN
                    RAISE EXCEPTION 'Definición inesperada en public.app_inbound_tce_trabajadores_del_contrato(uuid,uuid), paso 2';
                END IF;
                origen := $antes$END, f.corregible, f.retirada$antes$;
                destino := $despues$END, f.corregible$despues$;
                previo := cuerpo;
                cuerpo := replace(cuerpo, origen, destino);
                IF cuerpo = previo OR length(cuerpo) - length(previo) <> length(destino) - length(origen) THEN
                    RAISE EXCEPTION 'Definición inesperada en public.app_inbound_tce_trabajadores_del_contrato(uuid,uuid), paso 3';
                END IF;
                origen := $antes$"Corregible" boolean, "Retirada" boolean)$antes$;
                destino := $despues$"Corregible" boolean)$despues$;
                previo := cuerpo;
                cuerpo := replace(cuerpo, origen, destino);
                IF cuerpo = previo OR length(cuerpo) - length(previo) <> length(destino) - length(origen) THEN
                    RAISE EXCEPTION 'Definición inesperada en public.app_inbound_tce_trabajadores_del_contrato(uuid,uuid), paso 4';
                END IF;
                IF NOT has_function_privilege('cae_app_runtime','public.app_inbound_tce_trabajadores_del_contrato(uuid,uuid)','EXECUTE') THEN
                    RAISE EXCEPTION 'Revisar el permiso previo de ejecución en public.app_inbound_tce_trabajadores_del_contrato(uuid,uuid)';
                END IF;
                DROP FUNCTION public.app_inbound_tce_trabajadores_del_contrato(uuid,uuid);
                EXECUTE cuerpo;
            END $cambio$;
            REVOKE ALL ON FUNCTION public.app_inbound_tce_trabajadores_del_contrato(uuid,uuid) FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;
            GRANT EXECUTE ON FUNCTION public.app_inbound_tce_trabajadores_del_contrato(uuid,uuid) TO cae_app_runtime;
            """);
    }
}
