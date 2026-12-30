namespace CaeManager.Migrations.PostgreSQL.Migrations;

// Complemento del mismo turno que AmbitoOriginalAutorizadoInbound. Se extiende la lista que ya
// pasó las guardas de lectura y de identidad. No se devuelven fechas de alta ni destinos de terceros.
internal static class GeneralesAceptadosInbound
{
    internal const string Revertir = PropietarioFuncionesInbound.Comprobar + "\n"
        + "DROP FUNCTION public.app_inbound_tec_veredictos_v5();";

    internal const string Aplicar = PropietarioFuncionesInbound.Comprobar + "\n" + """
        DO $historico$
        DECLARE
            cuerpo text;
            antes text;
            despues text;
            cambio record;
        BEGIN
            SELECT pg_catalog.pg_get_functiondef(p.oid) INTO STRICT cuerpo
              FROM pg_catalog.pg_proc p
             WHERE p.oid = 'public.app_inbound_tec_veredictos_v4()'::regprocedure
               AND p.prosecdef AND pg_catalog.pg_get_userbyid(p.proowner) = current_user
               AND pg_catalog.has_function_privilege('cae_app_runtime', p.oid, 'EXECUTE');
            FOR cambio IN SELECT * FROM (VALUES
                ('"EquivalenciaReservada" boolean)', '"EquivalenciaReservada" boolean, "GeneralesAdmitidos" uuid[])'),
                ('eq.requisitos, sal.aceptada', $niveles$eq.requisitos, sal.aceptada,
                  CASE WHEN sal.aceptada OR e."Estado" <> 'Aceptada' OR NOT EXISTS (
                      SELECT FROM public."Documentos" d WHERE d."TenantId" = v_tec AND d."Id" = e."DocumentoOrigenId"
                        AND d."DestinatarioTenantTceId" IS NULL AND d."DestinatarioCentroTceId" IS NULL
                        AND d."TrabajadorId" IS NOT DISTINCT FROM e."TrabajadorOrigenId"
                  ) THEN '{}'::uuid[] ELSE ARRAY(
                      SELECT DISTINCT n."RequisitoId"
                        FROM niveles_especificos n
                        LEFT JOIN public."RequisitosPlantilla" r ON r."TenantId" = e."TenantId"
                         AND r."Id" = n."RequisitoId" AND r."TipoDocumentoId" = n."TipoDocumentoId"
                         AND n."CapaPlantilla" <> 'ExigenciaContrato'
                        LEFT JOIN public."PlantillasRequisitos" pl ON pl."TenantId" = r."TenantId" AND pl."Id" = r."PlantillaId"
                        LEFT JOIN public."AjustesRequisitoContrato" ai ON ai."TenantId" = e."TenantId"
                         AND ai."ContratoAccesoId" = c."Id" AND ai."Id" = n."RequisitoId"
                         AND ai."TipoDocumentoId" = n."TipoDocumentoId" AND ai."Clase" = 'Incluir'
                         AND n."CapaPlantilla" = 'ExigenciaContrato'
                        CROSS JOIN LATERAL (
                            SELECT CASE WHEN ai."Id" IS NOT NULL THEN (
                                WITH RECURSIVE serie AS (
                                    SELECT ai."VigenteDesde" AS desde, ai."CreadoEnUtc" AS alta
                                    UNION ALL
                                    SELECT a."VigenteDesde", a."CreadoEnUtc"
                                      FROM serie s JOIN public."AjustesRequisitoContrato" a
                                        ON a."TenantId" = e."TenantId" AND a."ContratoAccesoId" = c."Id"
                                       AND a."TipoDocumentoId" = ai."TipoDocumentoId" AND a."Clase" = 'Incluir'
                                       AND a."AnuladoEnUtc" IS NULL AND NOT a."EstaEliminado"
                                       AND a."AmbitoDocumento" = ai."AmbitoDocumento"
                                       AND a."VigenteHasta" = s.desde - 1 AND a."VigenteDesde" < s.desde
                                )
                                SELECT greatest((SELECT alta FROM serie ORDER BY desde LIMIT 1),
                                    (SELECT (max(a."VigenteHasta") + 1)::timestamp AT TIME ZONE 'Europe/Madrid'
                                       FROM public."AjustesRequisitoContrato" a
                                      WHERE a."TenantId" = e."TenantId" AND a."ContratoAccesoId" = c."Id"
                                        AND a."TipoDocumentoId" = ai."TipoDocumentoId" AND a."Clase" = 'Incluir'
                                        AND a."AnuladoEnUtc" IS NULL AND NOT a."EstaEliminado"
                                        AND a."AmbitoDocumento" IS DISTINCT FROM ai."AmbitoDocumento"
                                        AND a."VigenteHasta" < ai."VigenteDesde"))
                            ) WHEN r."Id" IS NOT NULL AND pl."Id" IS NOT NULL THEN greatest(r."CreadoEnUtc",
                                CASE WHEN n."AsignacionPerfilId" IS NULL AND pl."Tipo" = 'PorRiesgo' THEN (
                                    SELECT min(coalesce(x."ValidadoEnUtc", x."CreadoEnUtc")) FROM public."RiesgosContrato" x
                                     WHERE x."TenantId" = e."TenantId" AND x."ContratoAccesoId" = c."Id"
                                       AND x."RiesgoId" = pl."RiesgoId" AND x."Validado" AND NOT x."EstaEliminado")
                                WHEN n."AsignacionPerfilId" IS NULL AND pl."Tipo" = 'PorActividad' THEN (
                                    WITH RECURSIVE tramos AS (
                                        (SELECT a."VigenteDesde" AS desde, a."CreadoEnUtc" AS alta
                                           FROM public."ActividadesContrato" a
                                          WHERE a."TenantId" = e."TenantId" AND a."ContratoAccesoId" = c."Id"
                                            AND a."ActividadId" = pl."ActividadId" AND NOT a."EstaEliminado"
                                            AND (a."CerradaEnUtc" IS NULL OR a."VigenteHasta" IS NOT NULL)
                                            AND (a."VigenteDesde" IS NULL OR a."VigenteDesde" <= v_hoy)
                                            AND (a."VigenteHasta" IS NULL OR a."VigenteHasta" >= v_hoy)
                                          ORDER BY a."VigenteDesde" DESC NULLS LAST LIMIT 1)
                                        UNION ALL
                                        SELECT a."VigenteDesde", a."CreadoEnUtc" FROM tramos t
                                          JOIN public."ActividadesContrato" a ON a."TenantId" = e."TenantId"
                                           AND a."ContratoAccesoId" = c."Id" AND a."ActividadId" = pl."ActividadId"
                                           AND NOT a."EstaEliminado" AND a."VigenteHasta" = t.desde - 1
                                           AND (a."VigenteDesde" IS NULL OR a."VigenteDesde" < t.desde)
                                    ) SELECT alta FROM tramos ORDER BY desde NULLS FIRST LIMIT 1)
                                END)
                            END AS desde
                        ) corte
                       WHERE n."ContratoAccesoId" = c."Id" AND n."CentroId" = c."CentroId"
                         AND (n."TipoDocumentoId" = e."TipoDocumentoId" OR n."RequisitoId" = ANY(eq.requisitos))
                         AND ((n."Entidad" = 'Empresa' AND e."TrabajadorOrigenId" IS NULL)
                          OR (n."Entidad" = 'Trabajador' AND e."TrabajadorOrigenId" IS NOT NULL
                              AND NOT (e."TrabajadorOrigenId" = ANY(COALESCE(n."NoAplicaSujetoIds", '{}'::uuid[])))
                              AND EXISTS (SELECT FROM asignados a WHERE a."TenantTceId" = e."TenantId"
                                  AND a."ContratoAccesoId" = c."Id" AND a."CentroId" = c."CentroId"
                                  AND a."TrabajadorId" = e."TrabajadorOrigenId"
                                  AND (n."AsignacionPerfilId" IS NULL OR n."AsignacionPerfilId" = a."Id"))))
                         AND e."ValidadaEnUtc" >= corte.desde
                         AND NOT EXISTS (SELECT FROM public."VeredictosInbound" z
                             WHERE z."TenantId" = e."TenantId" AND z."ContratoAccesoId" = c."Id"
                               AND z."EvidenciaId" = e."Id" AND z."Estado" = 'Materializado' AND z."Tipo" = 'Validado'
                               AND z."MaterializadoEnUtc" = e."ValidadaEnUtc" AND z."RegistradoEnUtc" < corte.desde)
                  ) END$niveles$),
                ('WITH base AS MATERIALIZED', $ctes$WITH niveles_especificos AS MATERIALIZED (
                    SELECT n.* FROM public.app_inbound_tec_requerimientos_perfil() n
                     WHERE n."AmbitoDocumento" IN ('EspecificoCentro', 'EspecificoTce')
                ), base AS MATERIALIZED$ctes$)
            ) AS cambios(anterior, nuevo) LOOP
                antes := cambio.anterior;
                despues := cambio.nuevo;
                IF pg_catalog.array_length(pg_catalog.string_to_array(cuerpo, antes), 1) IS DISTINCT FROM 2 THEN
                    RAISE EXCEPTION 'Proyección inesperada en veredictos de Inbound';
                END IF;
                cuerpo := pg_catalog.replace(cuerpo, antes, despues);
            END LOOP;
            -- Una versión adicional mantiene el contrato y los permisos de la v4 durante el despliegue.
            cuerpo := pg_catalog.replace(cuerpo, 'CREATE OR REPLACE FUNCTION public.app_inbound_tec_veredictos_v4()',
                'CREATE FUNCTION public.app_inbound_tec_veredictos_v5()');
            IF pg_catalog.strpos(cuerpo, 'CREATE FUNCTION public.app_inbound_tec_veredictos_v5()') <> 1 THEN
                RAISE EXCEPTION 'No se pudo identificar la firma de veredictos de Inbound';
            END IF;
            EXECUTE cuerpo;
            REVOKE ALL ON FUNCTION public.app_inbound_tec_veredictos_v5()
                FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;
            GRANT EXECUTE ON FUNCTION public.app_inbound_tec_veredictos_v5() TO cae_app_runtime;
        END
        $historico$;
        """;
}
