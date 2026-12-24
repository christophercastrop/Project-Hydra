using CaeManager.Migrations.PostgreSQL.Migrations;

namespace CaeManager.Migrations.PostgreSQL;

/// <summary>
/// El listado documental entre Tenants, para varios contratos en una sola llamada.
/// <c>app_inbound_documentos_autorizados_lote</c> hace por una lista de contratos lo que la <c>_v2</c> por uno, con la misma
/// autoridad contrato a contrato y una traza Listado por contrato concedido. La <c>_v2</c> no se toca: la usa la ranura que
/// todavía no se ha actualizado.
/// </summary>
public static class LecturasInboundPorLoteSql
{
    /// <summary>La auxiliar vigente, a la que vuelve el Down.</summary>
    public const string AuxiliarAnterior = LecturaInboundPorParticipacion.AuxiliarPorParticipacion;

    /// <summary>
    /// La misma auxiliar en PL/pgSQL, que guarda su plan durante la sesión: en SQL se vuelve a planificar en cada llamada, y se
    /// llama una vez por contrato. El cuerpo es el de <see cref="AuxiliarAnterior"/>, sin copiarlo. <c>RETURN (SELECT …)</c> no
    /// puede encontrar dos filas ni ninguna: la consulta agrega sin <c>GROUP BY</c>, que da siempre exactamente una. No declara
    /// variables, y ninguno de sus tres parámetros se llama como una columna. <c>CREATE OR REPLACE</c> conserva el propietario y
    /// los privilegios; el resto de atributos son los del texto anterior.
    /// </summary>
    public static string AuxiliarConPlanGuardado =>
        UnaSolaVez(UnaSolaVez(UnaSolaVez(AuxiliarAnterior.ReplaceLineEndings("\n"),
            "LANGUAGE sql STABLE", "LANGUAGE plpgsql STABLE"),
            "AS $$\n", "AS $$\nBEGIN\n  RETURN (\n"),
            ";\n$$;", ");\nEND;\n$$;");

    public const string CrearDocumentosDelLote = """
        CREATE FUNCTION public.app_inbound_documentos_autorizados_lote(p_contratos uuid[])
         RETURNS TABLE("ContratoAccesoId" uuid, "DocumentoId" uuid, "TrabajadorId" uuid, "TrabajadorNombre" text, "TrabajadorApellidos" text, "TrabajadorDni" text, "TipoDocumentoNombre" text, "FechaEmision" date, "FechaVencimiento" date, "EstadoVigencia" integer, "SoloConclusionAptitud" boolean, "SubidoPorQuienLee" boolean, "SubidoUtc" timestamp with time zone, "EvidenciaAnteriorId" uuid)
         LANGUAGE plpgsql
         SECURITY DEFINER
         SET search_path TO 'pg_catalog', 'pg_temp'
        AS $function$
        #variable_conflict use_column
        DECLARE
            v_lector uuid;
            v_usuario uuid;
            v_hoy date;
        BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles
                            WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                RAISE EXCEPTION 'El rol % no evita la RLS: la lectura Inbound no puede comprobar los datos del Tenant propietario', current_user;
            END IF;
            IF NOT COALESCE(public.app_ctx_valido(), false) OR public.app_ctx_tenant_id() IS NULL OR public.app_ctx_usuario_id() IS NULL THEN
                RAISE EXCEPTION 'Sin contexto firmado con Tenant y usuario: no se lee nada de otro Tenant.' USING ERRCODE = '42501';
            END IF;
            IF pg_catalog.cardinality(p_contratos) > 4096 THEN
                RAISE EXCEPTION 'Como máximo 4096 contratos de acceso por llamada.' USING ERRCODE = '22023';
            END IF;
            v_lector := public.app_ctx_tenant_id();
            v_usuario := public.app_ctx_usuario_id();
            v_hoy := (pg_catalog.now() AT TIME ZONE 'Europe/Madrid')::date;
            RETURN QUERY
                WITH lec AS MATERIALIZED (
                    SELECT p.contrato, l.tenant_contratista, l.consentimiento_id, l.centro_id
                      FROM (SELECT DISTINCT u.id AS contrato FROM pg_catalog.unnest(p_contratos) u(id) WHERE u.id IS NOT NULL) p
                     CROSS JOIN LATERAL public.app_inbound_lectura_del_contrato(v_lector, p.contrato, v_hoy) l
                ), traza AS (
                    INSERT INTO public."AccesosLecturaInbound" ("Id", "TenantId", "AutorizacionId", "ConsentimientoId", "ContratoAccesoId",
                                                                "TenantLectorId", "TenantOrigenLectorId", "UsuarioId", "DocumentoId", "Tipo", "MomentoUtc")
                    SELECT public.app_inbound_nuevo_id(), l.tenant_contratista, NULL::uuid, l.consentimiento_id, l.contrato,
                           v_lector, NULLIF(public.app_ctx_tenant_origen_id(), v_lector), v_usuario, NULL::uuid, 'Listado', pg_catalog.now()
                      FROM lec l
                ), autorizados AS MATERIALIZED (
                    SELECT l.contrato, l.tenant_contratista, x.documento
                      FROM lec l
                     CROSS JOIN LATERAL public.app_inbound_documentos_del_contrato(
                                            l.tenant_contratista, v_lector, l.contrato, l.centro_id) x(documento)
                )
                SELECT z.contrato, d."Id", d."TrabajadorId", t."Nombre"::text, t."Apellidos"::text, t."Dni"::text, td."Nombre"::text,
                       d."FechaEmision", d."FechaVencimiento", d."EstadoVigencia", td."SoloConclusionAptitud",
                       COALESCE(d."SubidoPorUsuarioId" = v_usuario OR d."SubidoPorActorRealUsuarioId" = v_usuario, false), d."CreadoEnUtc", CASE WHEN NOT td."SoloConclusionAptitud" AND td."Sensibilidad" <> 'CategoriaEspecialSalud' THEN (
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
               AND e."ContratoAccesoId" = z.contrato AND e."TenantOrigenId" = d."TenantId"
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
                     WHERE pa."TenantId" = v_lector AND pa."ContratoAccesoId" = z.contrato
                       AND pa."TenantContratistaId" = d."TenantId" AND NOT pa."EstaEliminado"
                       AND pa."FechaAlta" <= v_hoy
                       AND (pa."Estado" = 'Activa' OR (pa."Estado" = 'Retirada' AND v_hoy < pa."FechaRetirada")))
             ORDER BY pg_catalog.cardinality(c.ruta), e."SubidoEnUtc" IS NULL, e."EsRevalidacionPorCorte" DESC, e."ValidadaEnUtc" DESC, e."Id"
             LIMIT 1
        ) END
                  FROM autorizados z
                  JOIN public."Documentos" d ON d."TenantId" = z.tenant_contratista AND d."Id" = z.documento
                  JOIN public."TiposDocumento" td ON td."TenantId" = d."TenantId" AND td."Id" = d."TipoDocumentoId"
                  LEFT JOIN public."Trabajadores" t ON t."TenantId" = d."TenantId" AND t."Id" = d."TrabajadorId"
                 ORDER BY z.contrato, d."TrabajadorId" NULLS FIRST, td."Nombre", d."FechaEmision", d."Id";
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
              FROM pg_catalog.pg_proc p WHERE p.oid = 'public.app_inbound_documentos_autorizados_v2(uuid)'::regprocedure;
            EXECUTE pg_catalog.format('ALTER FUNCTION public.app_inbound_documentos_autorizados_lote(uuid[]) OWNER TO %I', propietario);
        END $$;
        REVOKE ALL ON FUNCTION public.app_inbound_documentos_autorizados_lote(uuid[])
            FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;
        GRANT EXECUTE ON FUNCTION public.app_inbound_documentos_autorizados_lote(uuid[]) TO cae_app_runtime;
        """;

    public const string Borrar = "DROP FUNCTION public.app_inbound_documentos_autorizados_lote(uuid[]);";

    private static string UnaSolaVez(string texto, string anterior, string nuevo)
    {
        var primera = texto.IndexOf(anterior, StringComparison.Ordinal);
        if (primera < 0 || texto.IndexOf(anterior, primera + anterior.Length, StringComparison.Ordinal) >= 0)
            throw new InvalidOperationException($"Se esperaba una sola aparición de «{anterior}».");
        return texto.Remove(primera, anterior.Length).Insert(primera, nuevo);
    }
}