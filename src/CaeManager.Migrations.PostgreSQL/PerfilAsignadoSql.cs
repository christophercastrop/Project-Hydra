namespace CaeManager.Migrations.PostgreSQL;

/// <summary>Para el turno de L16. El permiso de la función anterior permanece retirado.</summary>
public static class PerfilAsignadoSql
{
    public const string Crear = """
            CREATE FUNCTION public.app_inbound_perfil_asignado(p_contrato uuid, p_trabajador uuid)
                RETURNS TABLE("TenantTceId" uuid, "ContratoId" uuid, "TenantOrigenId" uuid, "Dia" date,
                              "TrabajadorId" uuid, "CodigoPuesto" text, "CodigosActividades" text[], "CodigosRiesgos" text[])
                LANGUAGE plpgsql SECURITY DEFINER
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
            #variable_conflict use_column
            DECLARE
                v_lector uuid;
                v_usuario uuid;
                v_hoy date;
                v_lec record;
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles
                                WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                    RAISE EXCEPTION 'El rol % no evita la RLS: la lectura Inbound no puede comprobar los datos del Tenant propietario', current_user;
                END IF;
                IF NOT COALESCE(public.app_ctx_valido(), false) OR public.app_ctx_tenant_id() IS NULL OR public.app_ctx_usuario_id() IS NULL THEN
                    RAISE EXCEPTION 'Sin contexto firmado con Tenant y usuario: no se lee nada de otro Tenant.' USING ERRCODE = '42501';
                END IF;
                IF pg_catalog.current_setting('transaction_isolation') <> 'read committed' THEN
                    RAISE EXCEPTION 'La lectura de perfiles Inbound solo se ejecuta en READ COMMITTED: con otra instantánea no vería una revocación ya confirmada.' USING ERRCODE = '25000';
                END IF;
                v_lector := public.app_ctx_tenant_id();
                v_usuario := public.app_ctx_usuario_id();
                v_hoy := (pg_catalog.now() AT TIME ZONE 'Europe/Madrid')::date;
                SELECT * INTO v_lec FROM public.app_inbound_lectura_del_contrato(v_lector, p_contrato, v_hoy);
                IF NOT FOUND THEN
                    RETURN;
                END IF;
                RETURN QUERY
                    WITH lec AS MATERIALIZED (
                        SELECT 1 AS ok
                          FROM public.app_inbound_lectura_del_contrato(v_lector, p_contrato, v_hoy) l
                         WHERE l.tenant_contratista = v_lec.tenant_contratista
                           AND l.consentimiento_id = v_lec.consentimiento_id
                           AND l.centro_id = v_lec.centro_id),
                    traza AS (
                        INSERT INTO public."AccesosLecturaInbound" ("Id", "TenantId", "AutorizacionId", "ConsentimientoId", "ContratoAccesoId",
                                                                    "TenantLectorId", "TenantOrigenLectorId", "UsuarioId", "DocumentoId", "Tipo", "MomentoUtc")
                        SELECT public.app_inbound_nuevo_id(), v_lec.tenant_contratista, NULL::uuid, v_lec.consentimiento_id, p_contrato,
                               v_lector, NULLIF(public.app_ctx_tenant_origen_id(), v_lector), v_usuario, NULL::uuid, 'Perfiles', pg_catalog.now()
                          FROM lec)
                    SELECT v_lector, p_contrato, p."TenantId", v_hoy, p."TrabajadorId", p."CodigoPuesto"::text,
                           p."CodigosActividades", p."CodigosRiesgos"
                      FROM public."PerfilesTrabajador" p
                     WHERE p."TenantId" = v_lec.tenant_contratista AND p."TrabajadorId" = p_trabajador
                       AND p."VigenteDesde" <= v_hoy AND EXISTS (SELECT 1 FROM lec)
                       AND p."TrabajadorId" IN (SELECT x FROM public.app_inbound_trabajadores_del_contrato(
                           v_lec.tenant_contratista, v_lector, p_contrato, v_lec.centro_id) x)
                     ORDER BY p."VigenteDesde" DESC LIMIT 1;
            END;
            $$;
            -- Una invocación por pareja. Cada lectura comprueba la firma y deja su propia traza.
            CREATE FUNCTION public.app_inbound_perfiles_asignados(p_contratos uuid[], p_trabajadores uuid[])
                RETURNS TABLE("TenantTceId" uuid, "ContratoId" uuid, "TenantOrigenId" uuid, "Dia" date,
                              "TrabajadorId" uuid, "CodigoPuesto" text, "CodigosActividades" text[], "CodigosRiesgos" text[])
                LANGUAGE sql VOLATILE SECURITY INVOKER
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
                    SELECT p.*
                      FROM unnest(p_contratos, p_trabajadores) s(contrato,persona)
                      CROSS JOIN LATERAL public.app_inbound_perfil_asignado(s.contrato,s.persona) p
                $$;
            REVOKE ALL ON FUNCTION public.app_inbound_perfiles_asignados(uuid[],uuid[])
                FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
            -- El Actor Sistema no puede leer una declaración. Solo resuelve identificadores de
            -- plantillas del propio Tenant para sujetos que ya tienen evidencia en ese contrato.
            CREATE FUNCTION public.app_inbound_capas_de_proceso(p_contratos uuid[], p_trabajadores uuid[])
                RETURNS TABLE("ContratoId" uuid, "TrabajadorId" uuid, "PlantillaId" uuid)
                LANGUAGE plpgsql STABLE SECURITY DEFINER
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
            DECLARE
                destino uuid;
                hoy date := (pg_catalog.statement_timestamp() AT TIME ZONE 'Europe/Madrid')::date;
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles
                                WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                    RAISE EXCEPTION 'El rol % no evita la RLS del Tenant propietario', current_user;
                END IF;
                SELECT tenant_id INTO destino FROM public.app_contexto_validado()
                 WHERE valido AND usuario_id IS NULL
                   AND pg_catalog.split_part(pg_catalog.current_setting('app.contexto', true), '|', 6) = 'ambito';
                IF destino IS NULL THEN
                    RAISE EXCEPTION 'Falta el ámbito firmado del proceso' USING ERRCODE='42501';
                END IF;
                IF pg_catalog.current_setting('transaction_isolation') <> 'read committed' THEN
                    RAISE EXCEPTION 'La comprobación requiere READ COMMITTED' USING ERRCODE='25000';
                END IF;
                RETURN QUERY
                WITH sujetos AS MATERIALIZED (
                    SELECT DISTINCT e."ContratoAccesoId" AS contrato, e."TrabajadorOrigenId" AS persona,
                           e."TenantOrigenId" AS origen
                      FROM unnest(p_contratos, p_trabajadores) s(contrato,persona)
                      JOIN public."EvidenciasInbound" e ON e."TenantId"=destino AND NOT e."EstaEliminado"
                       AND e."ContratoAccesoId"=s.contrato AND e."TrabajadorOrigenId"=s.persona
                      JOIN LATERAL public.app_inbound_lectura_del_contrato(destino,s.contrato,hoy) l
                        ON l.tenant_contratista=e."TenantOrigenId"
                     WHERE s.persona IN (SELECT x FROM public.app_inbound_trabajadores_del_contrato(
                           l.tenant_contratista,destino,s.contrato,l.centro_id) x)
                )
                SELECT s.contrato, s.persona, p."Id"
                  FROM sujetos s
                  JOIN LATERAL (
                      SELECT d.* FROM public."PerfilesTrabajador" d
                       WHERE d."TenantId"=s.origen AND d."TrabajadorId"=s.persona AND d."VigenteDesde"<=hoy
                       ORDER BY d."VigenteDesde" DESC LIMIT 1
                  ) declarado ON true
                  LEFT JOIN LATERAL (
                      SELECT k.* FROM public."CorreccionesPerfilTrabajador" k
                       WHERE k."TenantId"=destino AND k."ContratoAccesoId"=s.contrato
                         AND k."TenantOrigenId"=s.origen AND k."TrabajadorOrigenId"=s.persona
                         AND k."VigenteDesde"<=hoy
                       ORDER BY k."Revision" DESC LIMIT 1
                  ) corregido ON NOT corregido."Retirada"
                  JOIN public."PlantillasRequisitos" p ON p."TenantId"=destino AND p."Activa" AND NOT p."EstaEliminado"
                   AND CASE WHEN corregido."Id" IS NOT NULL THEN
                       (p."Tipo"='PorPuesto' AND p."PuestoId"=corregido."PuestoId")
                       OR (p."Tipo"='PorActividad' AND p."ActividadId"=ANY(corregido."ActividadIds"))
                       OR (p."Tipo"='PorRiesgo' AND p."RiesgoId"=ANY(corregido."RiesgoIds"))
                   ELSE
                       (p."Tipo"='PorPuesto' AND EXISTS (SELECT FROM public."CatalogoPuestos" cp
                            WHERE cp."Id"=p."PuestoId" AND cp."Codigo"=declarado."CodigoPuesto"))
                       OR (p."Tipo"='PorActividad' AND EXISTS (SELECT FROM public."CatalogoActividades" ca
                            WHERE ca."Id"=p."ActividadId" AND ca."Codigo"=ANY(declarado."CodigosActividades")))
                       OR (p."Tipo"='PorRiesgo' AND EXISTS (SELECT FROM public."CatalogoRiesgos" cr
                            WHERE cr."Id"=p."RiesgoId" AND cr."Codigo"=ANY(declarado."CodigosRiesgos")))
                   END;
            END $$;
            REVOKE ALL ON FUNCTION public.app_inbound_capas_de_proceso(uuid[],uuid[])
                FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
            DO $$
            DECLARE propietario text;
            BEGIN
                SELECT pg_catalog.pg_get_userbyid(p.proowner) INTO STRICT propietario
                  FROM pg_catalog.pg_proc p WHERE p.oid = 'public.app_inbound_documentos_autorizados_v2(uuid)'::regprocedure;
                EXECUTE pg_catalog.format('ALTER FUNCTION public.app_inbound_capas_de_proceso(uuid[],uuid[]) OWNER TO %I', propietario);
                EXECUTE pg_catalog.format('ALTER FUNCTION public.app_inbound_perfil_asignado(uuid,uuid) OWNER TO %I', propietario);
            END $$;
            REVOKE ALL ON FUNCTION public.app_inbound_perfil_asignado(uuid,uuid)
                FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
            """;

    public const string Permisos = "GRANT EXECUTE ON FUNCTION public.app_inbound_capas_de_proceso(uuid[],uuid[]) TO cae_app_runtime; " +
        "GRANT EXECUTE ON FUNCTION public.app_inbound_perfiles_asignados(uuid[],uuid[]) TO cae_app_runtime; " +
        "GRANT EXECUTE ON FUNCTION public.app_inbound_perfil_asignado(uuid,uuid) TO cae_app_runtime;";
    public const string Borrar = "DROP FUNCTION public.app_inbound_capas_de_proceso(uuid[],uuid[]); " +
        "DROP FUNCTION public.app_inbound_perfiles_asignados(uuid[],uuid[]); " +
        "DROP FUNCTION public.app_inbound_perfil_asignado(uuid,uuid);";
}
