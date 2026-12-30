using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations;

public partial class CotejaAsignacionPendiente : Migration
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
                 WHERE p.oid = 'public.app_inbound_tce_asignaciones_del_contrato_v2(uuid,uuid)'::regprocedure
                   AND pg_catalog.pg_get_userbyid(p.proowner) = current_user AND p.prosecdef;
                origen := $antes$"DecididaEnUtc" timestamp with time zone)$antes$;
                destino := $despues$"DecididaEnUtc" timestamp with time zone, "EmpresaEmpleadora" text, "ReferenciaEmpleadora" text)$despues$;
                previo := cuerpo;
                cuerpo := replace(cuerpo, origen, destino);
                IF cuerpo = previo OR length(cuerpo) - length(previo) <> length(destino) - length(origen) THEN
                    RAISE EXCEPTION 'Definición inesperada en public.app_inbound_tce_asignaciones_del_contrato_v2(uuid,uuid), paso 1';
                END IF;
                origen := $antes$CASE WHEN a."Estado" = 'Confirmada' THEN t."Dni"::text END$antes$;
                destino := $despues$CASE WHEN cotejo.permitido THEN t."Dni"::text END$despues$;
                previo := cuerpo;
                cuerpo := replace(cuerpo, origen, destino);
                IF cuerpo = previo OR length(cuerpo) - length(previo) <> length(destino) - length(origen) THEN
                    RAISE EXCEPTION 'Definición inesperada en public.app_inbound_tce_asignaciones_del_contrato_v2(uuid,uuid), paso 2';
                END IF;
                origen := $antes$a."AsignadaEnUtc", a."DecididaEnUtc"$antes$;
                destino := $despues$a."AsignadaEnUtc", a."DecididaEnUtc",
                           CASE WHEN cotejo.permitido THEN e."RazonSocial"::text END,
                           CASE WHEN cotejo.permitido THEN pg_catalog.right(e."Id"::text,8) END$despues$;
                previo := cuerpo;
                cuerpo := replace(cuerpo, origen, destino);
                IF cuerpo = previo OR length(cuerpo) - length(previo) <> length(destino) - length(origen) THEN
                    RAISE EXCEPTION 'Definición inesperada en public.app_inbound_tce_asignaciones_del_contrato_v2(uuid,uuid), paso 3';
                END IF;
                origen := $antes$JOIN public."Trabajadores" t ON t."TenantId" = a."TenantId" AND t."Id" = a."TrabajadorId"$antes$;
                destino := $despues$JOIN public."Trabajadores" t ON t."TenantId" = a."TenantId" AND t."Id" = a."TrabajadorId"
                      LEFT JOIN public."Empresas" e
                        ON e."TenantId" = t."TenantId" AND e."Id" = COALESCE(t."EmpresaId",t."SubcontrataId")
                       AND NOT e."EstaEliminado"
                      CROSS JOIN LATERAL (SELECT a."RetiradaEnUtc" IS NULL
                         AND a."Estado" IN ('PendienteDeConfirmar','Confirmada') AS permitido) cotejo$despues$;
                previo := cuerpo;
                cuerpo := replace(cuerpo, origen, destino);
                IF cuerpo = previo OR length(cuerpo) - length(previo) <> length(destino) - length(origen) THEN
                    RAISE EXCEPTION 'Definición inesperada en public.app_inbound_tce_asignaciones_del_contrato_v2(uuid,uuid), paso 4';
                END IF;
                IF NOT has_function_privilege('cae_app_runtime','public.app_inbound_tce_asignaciones_del_contrato_v2(uuid,uuid)','EXECUTE') THEN
                    RAISE EXCEPTION 'Revisar el permiso previo de ejecución en public.app_inbound_tce_asignaciones_del_contrato_v2(uuid,uuid)';
                END IF;
                DROP FUNCTION public.app_inbound_tce_asignaciones_del_contrato_v2(uuid,uuid);
                EXECUTE cuerpo;
            END $cambio$;
            REVOKE ALL ON FUNCTION public.app_inbound_tce_asignaciones_del_contrato_v2(uuid,uuid) FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;
            GRANT EXECUTE ON FUNCTION public.app_inbound_tce_asignaciones_del_contrato_v2(uuid,uuid) TO cae_app_runtime;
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
                 WHERE p.oid = 'public.app_inbound_tce_asignaciones_del_contrato_v2(uuid,uuid)'::regprocedure
                   AND pg_catalog.pg_get_userbyid(p.proowner) = current_user AND p.prosecdef;
                origen := $antes$JOIN public."Trabajadores" t ON t."TenantId" = a."TenantId" AND t."Id" = a."TrabajadorId"
                      LEFT JOIN public."Empresas" e
                        ON e."TenantId" = t."TenantId" AND e."Id" = COALESCE(t."EmpresaId",t."SubcontrataId")
                       AND NOT e."EstaEliminado"
                      CROSS JOIN LATERAL (SELECT a."RetiradaEnUtc" IS NULL
                         AND a."Estado" IN ('PendienteDeConfirmar','Confirmada') AS permitido) cotejo$antes$;
                destino := $despues$JOIN public."Trabajadores" t ON t."TenantId" = a."TenantId" AND t."Id" = a."TrabajadorId"$despues$;
                previo := cuerpo;
                cuerpo := replace(cuerpo, origen, destino);
                IF cuerpo = previo OR length(cuerpo) - length(previo) <> length(destino) - length(origen) THEN
                    RAISE EXCEPTION 'Definición inesperada en public.app_inbound_tce_asignaciones_del_contrato_v2(uuid,uuid), paso 1';
                END IF;
                origen := $antes$a."AsignadaEnUtc", a."DecididaEnUtc",
                           CASE WHEN cotejo.permitido THEN e."RazonSocial"::text END,
                           CASE WHEN cotejo.permitido THEN pg_catalog.right(e."Id"::text,8) END$antes$;
                destino := $despues$a."AsignadaEnUtc", a."DecididaEnUtc"$despues$;
                previo := cuerpo;
                cuerpo := replace(cuerpo, origen, destino);
                IF cuerpo = previo OR length(cuerpo) - length(previo) <> length(destino) - length(origen) THEN
                    RAISE EXCEPTION 'Definición inesperada en public.app_inbound_tce_asignaciones_del_contrato_v2(uuid,uuid), paso 2';
                END IF;
                origen := $antes$CASE WHEN cotejo.permitido THEN t."Dni"::text END$antes$;
                destino := $despues$CASE WHEN a."Estado" = 'Confirmada' THEN t."Dni"::text END$despues$;
                previo := cuerpo;
                cuerpo := replace(cuerpo, origen, destino);
                IF cuerpo = previo OR length(cuerpo) - length(previo) <> length(destino) - length(origen) THEN
                    RAISE EXCEPTION 'Definición inesperada en public.app_inbound_tce_asignaciones_del_contrato_v2(uuid,uuid), paso 3';
                END IF;
                origen := $antes$"DecididaEnUtc" timestamp with time zone, "EmpresaEmpleadora" text, "ReferenciaEmpleadora" text)$antes$;
                destino := $despues$"DecididaEnUtc" timestamp with time zone)$despues$;
                previo := cuerpo;
                cuerpo := replace(cuerpo, origen, destino);
                IF cuerpo = previo OR length(cuerpo) - length(previo) <> length(destino) - length(origen) THEN
                    RAISE EXCEPTION 'Definición inesperada en public.app_inbound_tce_asignaciones_del_contrato_v2(uuid,uuid), paso 4';
                END IF;
                IF NOT has_function_privilege('cae_app_runtime','public.app_inbound_tce_asignaciones_del_contrato_v2(uuid,uuid)','EXECUTE') THEN
                    RAISE EXCEPTION 'Revisar el permiso previo de ejecución en public.app_inbound_tce_asignaciones_del_contrato_v2(uuid,uuid)';
                END IF;
                DROP FUNCTION public.app_inbound_tce_asignaciones_del_contrato_v2(uuid,uuid);
                EXECUTE cuerpo;
            END $cambio$;
            REVOKE ALL ON FUNCTION public.app_inbound_tce_asignaciones_del_contrato_v2(uuid,uuid) FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;
            GRANT EXECUTE ON FUNCTION public.app_inbound_tce_asignaciones_del_contrato_v2(uuid,uuid) TO cae_app_runtime;
            """);
    }
}
