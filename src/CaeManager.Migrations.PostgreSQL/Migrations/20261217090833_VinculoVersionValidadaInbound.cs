using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations;

public partial class VinculoVersionValidadaInbound : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql(Definicion());

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("DROP FUNCTION public.app_inbound_documentos_autorizados_v2(uuid);");

    // Conserva los filtros, el registro y los permisos de AnadeFechaSubidaLecturaInbound.
    private static string Definicion()
    {
        // Seguir solo sustituciones explícitas del mismo sujeto y tipo y de una única Participación vigente.
        // El corte se comprueba antes de elegir la evidencia. Nunca devolver ids históricos del Tenant TEC.
        const string expresion = """
            , CASE WHEN NOT td."SoloConclusionAptitud" AND td."Sensibilidad" <> 'CategoriaEspecialSalud' THEN (
                WITH RECURSIVE cadena AS (
                    SELECT d."Id" AS id, d."CreadoEnUtc" AS alta, NULL::timestamptz AS corte, ARRAY[d."Id"] AS ruta
                    UNION ALL
                    SELECT a."Id", a."CreadoEnUtc", a."SustituidoEnUtc", c.ruta || a."Id"
                      FROM cadena c
                      CROSS JOIN LATERAL (
                          SELECT p."Id", p."CreadoEnUtc", p."SustituidoEnUtc", pg_catalog.count(*) OVER () AS alternativas
                            FROM public."Documentos" p
                           WHERE p."TenantId" = d."TenantId"
                             AND p."SustituidoPorDocumentoId" = c.id
                             AND p."TipoDocumentoId" = d."TipoDocumentoId"
                             AND p."TrabajadorId" IS NOT DISTINCT FROM d."TrabajadorId"
                             AND p."EmpresaId" IS NOT DISTINCT FROM d."EmpresaId"
                             AND NOT p."EstaEliminado" AND p."AnonimizadoEnUtc" IS NULL
                             AND p."CreadoEnUtc" <= c.alta
                      ) a
                     WHERE a.alternativas = 1 AND NOT a."Id" = ANY(c.ruta)
                )
                SELECT e."Id"
                  FROM cadena c
                  JOIN public."EvidenciasInbound" e ON e."TenantId" = v_lector
                   AND e."ContratoAccesoId" = p_contrato AND e."TenantOrigenId" = d."TenantId"
                   AND e."DocumentoOrigenId" = c.id AND (e."SubidoEnUtc" = c.alta OR e."SubidoEnUtc" IS NULL)
                   AND e."TrabajadorOrigenId" IS NOT DISTINCT FROM d."TrabajadorId"
                  JOIN public."TiposDocumento" tce ON tce."TenantId" = v_lector AND tce."Id" = e."TipoDocumentoId"
                 WHERE c.id <> d."Id" AND e."Estado" = 'Aceptada' AND NOT e."SoloConclusionAptitud"
                   AND NOT tce."SoloConclusionAptitud" AND tce."Sensibilidad" <> 'CategoriaEspecialSalud'
                   -- El corte es la sustitución explícita del original aceptado, no la creación de la sustituta:
                   -- una aceptación entre las dos también releva.
                   AND e."ValidadaEnUtc" <= COALESCE(c.corte, d."CreadoEnUtc")
                   AND (SELECT pg_catalog.count(*) = 1 AND pg_catalog.bool_and(
                                   pa."CorteRequisitosEnUtc" IS NULL OR c.alta > pa."CorteRequisitosEnUtc")
                          FROM public."ParticipacionesContratoAcceso" pa
                         WHERE pa."TenantId" = v_lector AND pa."ContratoAccesoId" = p_contrato
                           AND pa."TenantContratistaId" = d."TenantId" AND NOT pa."EstaEliminado"
                           AND pa."FechaAlta" <= v_hoy
                           AND (pa."Estado" = 'Activa' OR (pa."Estado" = 'Retirada' AND v_hoy < pa."FechaRetirada")))
                 ORDER BY pg_catalog.cardinality(c.ruta), e."SubidoEnUtc" IS NULL, e."EsRevalidacionPorCorte" DESC, e."ValidadaEnUtc" DESC, e."Id"
                 LIMIT 1
            ) END
            """;
        return $$"""
            DO $migracion$
            DECLARE
                v_propietario name;
            BEGIN
                SELECT pg_catalog.pg_get_userbyid(p.proowner) INTO STRICT v_propietario
                  FROM pg_catalog.pg_proc p
                 WHERE p.oid = 'public.app_inbound_documentos_autorizados(uuid)'::regprocedure;

                CREATE FUNCTION public.app_inbound_documentos_autorizados_v2(p_contrato uuid)
                RETURNS TABLE("DocumentoId" uuid, "TrabajadorId" uuid, "TrabajadorNombre" text, "TrabajadorApellidos" text,
                              "TrabajadorDni" text, "TipoDocumentoNombre" text, "FechaEmision" date, "FechaVencimiento" date,
                              "EstadoVigencia" integer, "SoloConclusionAptitud" boolean, "SubidoPorQuienLee" boolean, "SubidoUtc" timestamptz, "EvidenciaAnteriorId" uuid)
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
                               v_lector, NULLIF(public.app_ctx_tenant_origen_id(), v_lector), v_usuario, NULL::uuid, 'Listado', pg_catalog.now()
                          FROM lec)
                    SELECT d."Id", d."TrabajadorId", t."Nombre"::text, t."Apellidos"::text, t."Dni"::text, td."Nombre"::text,
                           d."FechaEmision", d."FechaVencimiento", d."EstadoVigencia", td."SoloConclusionAptitud",
                           COALESCE(d."SubidoPorUsuarioId" = v_usuario OR d."SubidoPorActorRealUsuarioId" = v_usuario, false), d."CreadoEnUtc"{{expresion}}
                      FROM public."Documentos" d
                      JOIN public."TiposDocumento" td ON td."TenantId" = d."TenantId" AND td."Id" = d."TipoDocumentoId"
                      LEFT JOIN public."Trabajadores" t ON t."TenantId" = d."TenantId" AND t."Id" = d."TrabajadorId"
                     WHERE d."TenantId" = v_lec.tenant_contratista
                       AND EXISTS (SELECT 1 FROM lec)
                       AND d."Id" IN (SELECT public.app_inbound_documentos_del_contrato(
                                          v_lec.tenant_contratista, v_lector, p_contrato, v_lec.centro_id))
                     ORDER BY d."TrabajadorId" NULLS FIRST, td."Nombre", d."FechaEmision", d."Id";
            END;
            $$;
                REVOKE ALL ON FUNCTION public.app_inbound_documentos_autorizados_v2(uuid) FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;
                GRANT EXECUTE ON FUNCTION public.app_inbound_documentos_autorizados_v2(uuid) TO cae_app_runtime;
                EXECUTE pg_catalog.format('ALTER FUNCTION public.app_inbound_documentos_autorizados_v2(uuid) OWNER TO %I', v_propietario);
            END;
            $migracion$;
            """.ReplaceLineEndings("\n");
    }
}
