using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    public partial class ContrastaIdentidadCredencialAcceso : Migration
    {
        // Definición exacta de ExcluyeCentrosDeBajaDelCarneTec, incluidos los filtros de participación y asignación.
        private const string UnionCentro =
            """
            JOIN public."Centros" ce ON ce."TenantId" = c."TenantId" AND ce."Id" = c."CentroId"
            """;

        private static string Anterior => Sustituir(AlineaCierreRealLecturasInboundConAptitud.CredencialesAlineada,
            UnionCentro, UnionCentro + " AND NOT ce.\"EstaEliminado\"");

        // ValidadorIdentificacion.Normalizar: separadores, mayúsculas y cero inicial del DNI de siete cifras.
        // El documento ausente nunca acredita una coincidencia. Ninguno de los dos números sale de la función.
        private static string Normalizado(string columna) =>
            $$"""
            pg_catalog.regexp_replace(
                NULLIF(pg_catalog.upper(pg_catalog.translate({{columna}},
                    E'.- \t\n\u000B\f\r\u0085\u00A0\u1680\u2000\u2001\u2002\u2003\u2004\u2005\u2006\u2007\u2008\u2009\u200A\u2028\u2029\u202F\u205F\u3000',
                    '') COLLATE "C"), ''),
                '^([0-9]{7}[A-Z])$', E'0\\1')
            """;

        private static string CoincideDocumento =>
            $$"""
            EXISTS (
                SELECT 1 FROM public."Trabajadores" t
                 WHERE t."TenantId" = v_tec AND t."Id" = cr."TrabajadorOrigenId"
                   AND NOT t."EstaEliminado" AND t."AnonimizadoEnUtc" IS NULL
                   AND {{Normalizado("t.\"Dni\"")}} = {{Normalizado("cr.\"SujetoDocumentoIdentidad\"")}}
            )
            """;

        // Se genera una consulta por rama para que PostgreSQL nunca planifique un FOR SHARE en la lectura.
        // Ambas parten del conjunto autorizado completo, incluso si se solicitan todos los Trabajadores del Centro.
        private static string AsignacionesConCotejo(bool paraEmitir) =>
            $$"""
            SELECT a."TrabajadorId", a."ContratoAccesoId", a."CentroId",
                   EXISTS (
                       SELECT 1 FROM public."CredencialesAcceso" cr
                        WHERE cr."TenantId" = v_tce AND cr."TenantOrigenId" = p_tec AND cr."TrabajadorOrigenId" = a."TrabajadorId"
                          AND cr."Estado" = 'Emitida' AND NOT cr."EstaEliminado"
                          AND ({{Normalizado("t.\"Dni\"")}} = {{Normalizado("cr.\"SujetoDocumentoIdentidad\"")}}) IS NOT TRUE),
                   ({{Normalizado("t.\"Dni\"")}} = {{Normalizado("ev.\"SujetoDocumentoIdentidad\"")}}) IS NOT TRUE
              FROM public.app_inbound_tce_asignaciones_confirmadas(p_tec, p_centro, p_trabajador) a
              JOIN public."Trabajadores" t ON t."TenantId" = p_tec AND t."Id" = a."TrabajadorId"
                   AND NOT t."EstaEliminado" AND t."AnonimizadoEnUtc" IS NULL
              {{(paraEmitir ? "JOIN" : "LEFT JOIN")}} LATERAL (
                  SELECT e."SujetoDocumentoIdentidad" FROM public."EvidenciasInbound" e
                   WHERE e."TenantId" = v_tce AND e."TenantOrigenId" = p_tec
                     AND e."ContratoAccesoId" = a."ContratoAccesoId" AND e."TrabajadorOrigenId" = a."TrabajadorId"
                     AND e."Estado" = 'Aceptada' AND NOT e."EstaEliminado"
                   {{(paraEmitir ? "AND e.\"Id\" = p_evidencia FOR SHARE" : "ORDER BY e.\"ValidadaEnUtc\" DESC, e.\"Id\" LIMIT 1")}}
              ) ev ON true{{(paraEmitir ? " FOR SHARE OF t" : "")}};
            """;

        private static string Cotejo =>
            $$"""
            CREATE FUNCTION public.app_inbound_tce_coteja_identidad(p_tec uuid, p_centro uuid, p_trabajador uuid, p_evidencia uuid)
                RETURNS TABLE("TrabajadorId" uuid, "ContratoAccesoId" uuid, "CentroId" uuid,
                              "RequiereReemision" boolean, "FaltaValidarDocumento" boolean)
                LANGUAGE plpgsql VOLATILE SECURITY DEFINER
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
            DECLARE
                v_tce uuid;
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles
                                WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                    RAISE EXCEPTION 'El rol % no evita la RLS: la lectura Inbound no puede comprobar los datos del Tenant propietario', current_user;
                END IF;
                IF NOT COALESCE(public.app_ctx_valido(), false) OR public.app_ctx_tenant_id() IS NULL OR public.app_ctx_usuario_id() IS NULL THEN
                    RAISE EXCEPTION 'Sin contexto firmado con Tenant y usuario: no se lee nada de otro Tenant.' USING ERRCODE = '42501';
                END IF;
                v_tce := public.app_ctx_tenant_id();
                IF p_evidencia IS NULL THEN
                    RETURN QUERY {{AsignacionesConCotejo(paraEmitir: false)}}
                ELSIF NOT pg_catalog.current_setting('transaction_read_only')::boolean THEN
                    RETURN QUERY {{AsignacionesConCotejo(paraEmitir: true)}}
                END IF;
            END;
            $$;
            REVOKE ALL ON FUNCTION public.app_inbound_tce_coteja_identidad(uuid, uuid, uuid, uuid) FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;
            GRANT EXECUTE ON FUNCTION public.app_inbound_tce_coteja_identidad(uuid, uuid, uuid, uuid) TO cae_app_runtime;
            DO $propiedad$
            DECLARE
                v_propietario name;
            BEGIN
                SELECT pg_catalog.pg_get_userbyid(p.proowner) INTO STRICT v_propietario
                  FROM pg_catalog.pg_proc p
                 WHERE p.oid = 'public.app_inbound_tce_asignaciones_confirmadas(uuid, uuid, uuid)'::regprocedure;
                EXECUTE pg_catalog.format('ALTER FUNCTION public.app_inbound_tce_coteja_identidad(uuid, uuid, uuid, uuid) OWNER TO %I', v_propietario);
            END;
            $propiedad$;
            """.ReplaceLineEndings("\n");

        protected override void Up(MigrationBuilder migrationBuilder)
        {
            var conDocumento = Sustituir(Anterior, "(cr.\"Estado\" = 'Emitida') AS disponible",
                $"(cr.\"Estado\" = 'Emitida' AND {CoincideDocumento}) AS disponible");
            migrationBuilder.Sql(Sustituir(conDocumento, "AND NOT e.\"EstaEliminado\")",
                "AND e.\"Estado\" = 'Aceptada' AND NOT e.\"EstaEliminado\")"));
            migrationBuilder.Sql(Cotejo);
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP FUNCTION IF EXISTS public.app_inbound_tce_coteja_identidad(uuid, uuid, uuid, uuid);");
            migrationBuilder.Sql(Anterior);
        }

        private static string Sustituir(string sql, string anterior, string nuevo)
        {
            var inicio = sql.IndexOf(anterior, StringComparison.Ordinal);
            if (inicio < 0 || inicio != sql.LastIndexOf(anterior, StringComparison.Ordinal))
                throw new InvalidOperationException("Se esperaba una única coincidencia en la lectura de credenciales: " + anterior);
            return sql.Replace(anterior, nuevo.ReplaceLineEndings("\n"), StringComparison.Ordinal);
        }
    }
}
