namespace CaeManager.Migrations.PostgreSQL;

/// <summary>
/// Los veredictos que lee el Tenant de la Empresa contratista. <c>app_inbound_tec_veredictos_v4</c> devuelve las filas de la
/// <c>_v3</c> y añade qué niveles cubre cada evidencia por una equivalencia. La <c>_v3</c> no se toca: la usa la ranura que
/// todavía no se ha actualizado.
/// </summary>
public static class VeredictosTecConEquivalenciasSql
{
    public const string Crear = """
        CREATE FUNCTION public.app_inbound_tec_veredictos_v4()
         RETURNS TABLE("ContratoAccesoId" uuid, "DocumentoOrigenId" uuid, "TipoDocumentoId" uuid, "Estado" text, "CausaRechazo" text, "MotivoRechazo" text, "FechaVeredictoUtc" timestamp with time zone, "FechaEmision" date, "FechaVencimiento" date, "TipoTceAdmiteTolerancia" boolean, "Revisiones" text, "DocumentoAnteriorId" uuid, "TipoPropioBajaId" uuid, "TrabajadorBajaId" uuid, "EmpresaBajaId" uuid, "CreadoBajaEnUtc" timestamp with time zone, "RequisitosPorEquivalencia" uuid[], "EquivalenciaReservada" boolean)
         LANGUAGE plpgsql
         SECURITY DEFINER
         SET search_path TO 'pg_catalog', 'pg_temp'
        AS $function$
        #variable_conflict use_column
        DECLARE
            v_tec uuid;
            v_hoy date;
        BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles
                            WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                RAISE EXCEPTION 'El rol % no evita la RLS: la lectura Inbound no puede comprobar los datos del Tenant propietario', current_user;
            END IF;
            IF NOT COALESCE(public.app_ctx_valido(), false) OR public.app_ctx_tenant_id() IS NULL OR public.app_ctx_usuario_id() IS NULL THEN
                RAISE EXCEPTION 'Sin contexto firmado con Tenant y usuario: no se lee nada de otro Tenant.' USING ERRCODE = '42501';
            END IF;
            v_tec := public.app_ctx_tenant_id();
            v_hoy := (pg_catalog.now() AT TIME ZONE 'Europe/Madrid')::date;
            RETURN QUERY
        -- Solo la v3 decide qué veredictos, enlaces, bajas y datos de salud se pueden devolver.
        WITH base AS MATERIALIZED (SELECT * FROM public.app_inbound_tec_veredictos_v3()),
        visibles AS MATERIALIZED (
            SELECT n."ContratoAccesoId", n."RequisitoId", n."TipoDocumentoId", n."Entidad", n."NoAplicaSujetoIds", n."TiposEquivalentesNombres", n."AsignacionPerfilId"
              FROM public.app_inbound_tec_requerimientos_perfil() n
             WHERE EXISTS (SELECT 1 FROM public."RevalidacionesRequisitoInbound" z WHERE z."TenantOrigenId" = v_tec)
                OR EXISTS (SELECT 1 FROM public."ParticipacionesContratoAcceso" pq
                             JOIN public."EquivalenciasDocumentales" q ON q."TenantId" = pq."TenantId" AND q."Activa" AND NOT q."EstaEliminado"
                            WHERE pq."TenantContratistaId" = v_tec AND NOT pq."EstaEliminado")
        ), equivalentes AS MATERIALIZED (
            SELECT n."ContratoAccesoId", n."RequisitoId", n."TipoDocumentoId", n."Entidad", n."NoAplicaSujetoIds",
                   n."AsignacionPerfilId", q."TenantId", q."TipoDocumentoId" AS equivalente
              FROM visibles n
              JOIN public."EquivalenciasDocumentales" q ON q."RequisitoId" = n."RequisitoId"
               AND q."Activa" AND NOT q."EstaEliminado"
              JOIN public."TiposDocumento" pedido ON pedido."TenantId" = q."TenantId"
               AND pedido."Id" = n."TipoDocumentoId" AND NOT pedido."Archivado"
              JOIN public."TiposDocumento" admitido ON admitido."TenantId" = q."TenantId"
               AND admitido."Id" = q."TipoDocumentoId" AND NOT admitido."Archivado"
               AND admitido."Nombre"::text = ANY(n."TiposEquivalentesNombres")
        ), asignados AS MATERIALIZED (
            -- Misma condición que app_inbound_trabajadores_del_contrato, leída una vez: si cambia una, cambia la otra.
            SELECT a."Id", a."TenantTceId", a."ContratoAccesoId", a."CentroId", a."TrabajadorId"
              FROM public."AsignacionesTrabajadorContratoAcceso" a
              JOIN public."Trabajadores" t ON t."TenantId" = a."TenantId" AND t."Id" = a."TrabajadorId"
             WHERE a."TenantId" = v_tec
               AND a."RetiradaEnUtc" IS NULL
               AND a."Estado" = 'Confirmada'
               AND NOT t."EstaEliminado" AND t."AnonimizadoEnUtc" IS NULL
        )
        SELECT v."ContratoAccesoId", v."DocumentoOrigenId", v."TipoDocumentoId", v."Estado",
               v."CausaRechazo", v."MotivoRechazo", v."FechaVeredictoUtc", v."FechaEmision",
               v."FechaVencimiento", v."TipoTceAdmiteTolerancia",
               CASE WHEN pg_catalog.cardinality(eq.requisitos) = 0 THEN v."Revisiones"
                    WHEN e."Estado" = 'Aceptada' AND NOT e."SoloConclusionAptitud" AND NOT td."SoloConclusionAptitud"
                 AND td."Sensibilidad" IN ('SinDatosPersonales', 'DatosPersonales')
            THEN (
                SELECT jsonb_agg(jsonb_build_object('RequisitoId', x.requisito, 'Estado', x.estado, 'FechaUtc', x.fecha,
                                                  'Conservada', x.conservada)
                                 ORDER BY x.requisito)::text
                  FROM (
                      SELECT DISTINCT ON (s."RequisitoId") s."RequisitoId" AS requisito,
                             p."Estado" <> 'Activa' OR p."EstaEliminado" AS conservada,
                             CASE WHEN s."VersionEvidencia" <> e."Version" OR d."Id" IS NULL THEN 'Pendiente'
                                  WHEN d."Tipo" = 'Validado' THEN 'Validada'
                                  WHEN d."CausaRechazo" = 'Incompleto' THEN 'Incompleta'
                                  ELSE 'Rechazada' END AS estado,
                             CASE WHEN s."VersionEvidencia" = e."Version"
                                  THEN coalesce(d."CerradaEnUtc", s."SolicitadaEnUtc")
                                  ELSE s."SolicitadaEnUtc" END AS fecha
                        FROM public."RevalidacionesRequisitoInbound" s
                        JOIN public."RequisitosPlantilla" r ON r."TenantId" = s."TenantId" AND r."Id" = s."RequisitoId"
                          AND r."VersionTambienExistentes" = s."RevisionId" AND r."Activo"
                        JOIN public."ParticipacionesContratoAcceso" p ON p."TenantId" = s."TenantId"
                          AND p."ContratoAccesoId" = s."ContratoAccesoId" AND p."Id" = s."ParticipacionId"
                          AND p."TenantContratistaId" = v_tec
                        JOIN visibles n ON n."ContratoAccesoId" = s."ContratoAccesoId" AND n."RequisitoId" = s."RequisitoId"
                          AND (n."AsignacionPerfilId" IS NULL OR EXISTS (SELECT FROM asignados ax
                               WHERE ax."Id"=n."AsignacionPerfilId" AND ax."TenantTceId"=e."TenantId"
                                 AND ax."ContratoAccesoId"=e."ContratoAccesoId" AND ax."TrabajadorId"=e."TrabajadorOrigenId"))
                          AND (n."TipoDocumentoId" = s."TipoDocumentoId" OR n."RequisitoId" = ANY(eq.requisitos))
                        LEFT JOIN public."DecisionesRevalidacionInbound" d ON d."TenantId" = s."TenantId"
                          AND d."RevalidacionId" = s."Id" AND d."Estado" = 'Materializado'
                       WHERE s."TenantId" = e."TenantId" AND s."ContratoAccesoId" = e."ContratoAccesoId"
                         AND s."TenantOrigenId" = v_tec AND s."EvidenciaId" = e."Id"
                         AND s."DocumentoOrigenId" = e."DocumentoOrigenId" AND s."TipoDocumentoId" = e."TipoDocumentoId"
                         AND ((n."Entidad" = 'Empresa' AND e."TrabajadorOrigenId" IS NULL)
                           OR (n."Entidad" = 'Trabajador' AND e."TrabajadorOrigenId" IS NOT NULL
                               AND NOT (e."TrabajadorOrigenId" = ANY(coalesce(n."NoAplicaSujetoIds", '{}'::uuid[])))))
                       ORDER BY s."RequisitoId",
                                (NOT p."EstaEliminado" AND p."Estado" = 'Activa' AND p."FechaAlta" <= v_hoy) DESC,
                                CASE WHEN s."VersionEvidencia" <> e."Version" THEN 0
                                     WHEN d."Tipo" = 'Rechazado' THEN 1 ELSE 2 END,
                                s."SolicitadaEnUtc" DESC, s."Id" DESC
                  ) x
            ) ELSE v."Revisiones" END,
               v."DocumentoAnteriorId", v."TipoPropioBajaId", v."TrabajadorBajaId", v."EmpresaBajaId", v."CreadoBajaEnUtc",
               eq.requisitos, sal.aceptada
          FROM base v
          JOIN public."EvidenciasInbound" e ON e."ContratoAccesoId" = v."ContratoAccesoId"
           AND e."DocumentoOrigenId" = v."DocumentoOrigenId" AND e."TipoDocumentoId" = v."TipoDocumentoId"
           AND e."Estado"::text = v."Estado" AND e."TenantOrigenId" = v_tec AND NOT e."EstaEliminado"
           AND (CASE WHEN e."Estado" = 'Rechazada' THEN COALESCE(e."RechazadaEnUtc", e."ValidadaEnUtc")
                     ELSE e."ValidadaEnUtc" END) IS NOT DISTINCT FROM v."FechaVeredictoUtc"
                  JOIN public."ContratosAcceso" c ON c."TenantId" = e."TenantId" AND c."Id" = e."ContratoAccesoId"
                  JOIN public."TiposDocumento" td ON td."TenantId" = e."TenantId" AND td."Id" = e."TipoDocumentoId"
                 CROSS JOIN LATERAL (
                      -- Falla cerrado: una sensibilidad desconocida o nula cuenta como salud.
                      SELECT e."Estado" = 'Aceptada'
                             AND NOT COALESCE(NOT e."SoloConclusionAptitud" AND NOT td."SoloConclusionAptitud"
                                              AND td."Sensibilidad" IN ('SinDatosPersonales', 'DatosPersonales'), false) AS aceptada
                 ) sal
                 CROSS JOIN LATERAL (
                      SELECT COALESCE(pg_catalog.array_agg(DISTINCT n."RequisitoId" ORDER BY n."RequisitoId"), '{}'::uuid[]) AS requisitos
                        FROM equivalentes n
                       WHERE NOT sal.aceptada
                         AND n."ContratoAccesoId" = e."ContratoAccesoId"
                         AND n."TipoDocumentoId" <> e."TipoDocumentoId"
                         AND n."TenantId" = e."TenantId" AND n.equivalente = e."TipoDocumentoId"
                         AND ((n."Entidad" = 'Empresa' AND e."TrabajadorOrigenId" IS NULL)
                           OR (n."Entidad" = 'Trabajador' AND e."TrabajadorOrigenId" IS NOT NULL
                               AND EXISTS (SELECT 1 FROM asignados a
                                    WHERE a."TenantTceId" = e."TenantId" AND a."ContratoAccesoId" = e."ContratoAccesoId"
                                      AND a."CentroId" = c."CentroId" AND a."TrabajadorId" = e."TrabajadorOrigenId"
                                      AND (n."AsignacionPerfilId" IS NULL OR n."AsignacionPerfilId" = a."Id"))
                               AND NOT (e."TrabajadorOrigenId" = ANY(COALESCE(n."NoAplicaSujetoIds", '{}'::uuid[])))))
                 ) eq
         WHERE NOT (e."SoloConclusionAptitud" AND (e."Estado" = 'Aceptada' OR e."ConclusionAptitud" IS NOT NULL
                    OR EXISTS (SELECT 1 FROM public."EvidenciasInbound" x
                                WHERE x."TenantId" = e."TenantId" AND x."CorrigeEvidenciaId" = e."Id")))
           AND (e."SubidoEnUtc" IS NOT NULL OR NOT EXISTS (
               SELECT 1 FROM public."EvidenciasInbound" r
                WHERE r."TenantId" = e."TenantId" AND r."ContratoAccesoId" = e."ContratoAccesoId"
                  AND r."TenantOrigenId" = e."TenantOrigenId" AND r."DocumentoOrigenId" = e."DocumentoOrigenId"
                  AND r."EsRevalidacionPorCorte"))
         ORDER BY v."ContratoAccesoId", v."DocumentoOrigenId";
        END;
        $function$;
        """;

    /// <summary>El propietario se copia de la versión anterior, que evita la RLS. Solo el runtime puede ejecutarla.</summary>
    public const string Permisos = """
        DO $$
        DECLARE
            propietario text;
        BEGIN
            SELECT pg_catalog.pg_get_userbyid(p.proowner) INTO STRICT propietario
              FROM pg_catalog.pg_proc p WHERE p.oid = 'public.app_inbound_tec_veredictos_v3()'::regprocedure;
            EXECUTE pg_catalog.format('ALTER FUNCTION public.app_inbound_tec_veredictos_v4() OWNER TO %I', propietario);
        END $$;
        REVOKE ALL ON FUNCTION public.app_inbound_tec_veredictos_v4()
            FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;
        GRANT EXECUTE ON FUNCTION public.app_inbound_tec_veredictos_v4() TO cae_app_runtime;
        """;

    public const string Borrar = "DROP FUNCTION public.app_inbound_tec_veredictos_v4();";
}
