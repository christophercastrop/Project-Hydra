using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>
    /// Segundo corte de X-2 (decisión del 2026-12-04): <c>app_inbound_tec_requerimientos()</c> devuelve también al Tenant TEC el
    /// nivel que añade cada ajuste «Incluir» vigente del contrato de acceso y, en cada nivel de plantilla, los nombres de los tipos
    /// de documento equivalentes. Así la lectura del Tenant TEC pide lo mismo que la resolución por capas de C#
    /// (<c>ResolucionRequisitosPorCapas</c>, que usa <c>ValoradorRequisitoInbound</c> para la aptitud del Tenant TCE); lo vigila
    /// <c>RequerimientosTecParidadConResolucionPorCapasTests</c>. La resolución sigue en SQL (se descarta la opción C).
    /// <para>
    /// Qué cambia respecto a <see cref="AlineaLecturaRequerimientosTecConCapas"/>.
    /// (1) «Incluir» vigente hoy del contrato (no eliminado, <c>[VigenteDesde, VigenteHasta]</c> con el día de negocio): una fila
    /// por ajuste, como <c>NivelIncluido</c>. <c>"RequisitoId"</c> lleva el id del ajuste, porque el nivel no tiene requisito de
    /// plantilla, y <c>"CapaPlantilla"</c> vale <c>ExigenciaContrato</c> (la pantalla lo enseña como «Exigencia del contrato»,
    /// decisión del 2026-12-03). Vigencia, tolerancia, bloqueo, máscara de contratación, ámbito y criterio son los del ajuste; sin
    /// modo se toma «Lo pone el documento» y sin bloqueo, bloquea, como en el dominio (el esquema ya lo impide con CHECK).
    /// <c>"SePideA"</c> es <c>Todos</c>: un «Incluir» no se acota por el país de la Empresa contratista, tampoco en el dominio. Un
    /// «No aplica» nunca lo quita (<c>"NoAplicaSujetoIds"</c> vacío) ni tiene vigencia adicional.
    /// (2) <c>"TiposEquivalentesNombres"</c>: los nombres, en el catálogo del Tenant TCE, de los tipos de sus equivalencias activas
    /// y sin borrar que no son el del propio requisito, sin repetir y ordenados. Es solo texto («también vale», decisión del
    /// 2026-12-03): no cambia lo que se pide ni cuenta para el estado del requerimiento. Vacío en un nivel incluido.
    /// (3) El filtro de contratos (participación vigente del Tenant TEC, Activo sin cierre real, fechas y línea Inbound) se escribe
    /// una sola vez, en un CTE del que parten las dos ramas; el texto del filtro no cambia.
    /// </para>
    /// <para>
    /// Qué no cambia: la clave de cada fila de plantilla (contrato y requisito), las capas, el país, el «No aplica» y el
    /// «Modificar» de <see cref="AlineaLecturaRequerimientosTecConCapas"/>; las dos guardias (propietario que evita la RLS y
    /// contexto firmado con Tenant y usuario, 42501); el Tenant TEC tomado de <c>app_ctx_tenant_id()</c>; <c>SECURITY DEFINER</c>
    /// con el propietario de las migraciones, el <c>search_path</c> fijo y <c>EXECUTE</c> solo para <c>cae_app_runtime</c>.
    /// Ninguna columna identifica a un Gestor CAE ni a una persona del Tenant TCE (P-4): del «Incluir» no salen el motivo ni el
    /// autor, y de una equivalencia solo el nombre del tipo. No toca tablas ni políticas.
    /// </para>
    /// <para>
    /// La firma de salida crece (una columna al final), así que se borra y se vuelve a crear con los mismos privilegios:
    /// <c>CREATE OR REPLACE</c> no cambia el tipo de retorno. Compatible con la ranura anterior mientras drena: lee las columnas
    /// por nombre y la nueva le sobra; un nivel incluido lo enseña con el texto genérico de capa. Down vuelve a la definición de
    /// <see cref="AlineaLecturaRequerimientosTecConCapas"/>, que también borra y vuelve a crear con sus privilegios.
    /// </para>
    /// </summary>
    public partial class LecturaRequerimientosTecConInclusionesYEquivalencias : Migration
    {
        /// <summary>El Up, con el filtro por la participación vigente del Tenant TEC (IN-44, parte 2b3).</summary>
        public static readonly string RedefineFuncionRequerimientosTec = PorParticipacion(RedefinePorContrato);

        /// <summary>El cuerpo nuevo escrito con el filtro por contrato, que <see cref="PorParticipacion"/> sustituye.</summary>
        private const string RedefinePorContrato =
            """
            DROP FUNCTION public.app_inbound_tec_requerimientos();
            CREATE FUNCTION public.app_inbound_tec_requerimientos()
                RETURNS TABLE("ContratoAccesoId" uuid, "TenantTceNombre" text, "CentroId" uuid, "CentroNombre" text,
                              "ClienteEmpresarialNombre" text, "RequisitoId" uuid, "TipoDocumentoId" uuid, "TipoDocumentoNombre" text,
                              "Entidad" text, "Criterio" text, "ModoVigencia" text, "VigenciaMeses" integer, "ToleranciaDias" integer,
                              "BloqueaAcceso" boolean, "AmbitoDocumento" text, "CapaPlantilla" text, "SePideA" text,
                              "TiposContratacion" integer, "ModoVigenciaAdicional" text, "VigenciaMesesAdicional" integer,
                              "NoAplicaSujetoIds" uuid[], "TiposEquivalentesNombres" text[])
                LANGUAGE plpgsql VOLATILE SECURITY DEFINER
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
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
                    WITH c AS (
                        SELECT c.*
                          FROM public."ContratosAcceso" c
                         WHERE c."TenantContratistaId" = v_tec
                           AND NOT c."EstaEliminado"
                           AND c."Estado" = 'Activo'
                           AND c."FechaCierreReal" IS NULL
                           AND c."FechaInicio" <= v_hoy
                           AND (c."FechaFin" IS NULL OR v_hoy <= c."FechaFin")
                           AND EXISTS (SELECT 1 FROM public."ProductosContratados" pc
                                        WHERE pc."TenantId" = c."TenantId" AND pc."Linea" = 'Inbound'
                                          AND pc."Estado" = 'Vigente' AND NOT pc."EstaEliminado"
                                          AND pc."VigenteDesdeUtc" <= pg_catalog.clock_timestamp())
                    )
                    SELECT c."Id", tn."Nombre"::text, ce."Id", ce."Nombre"::text, ec."RazonSocial"::text,
                           r."Id", r."TipoDocumentoId", td."Nombre"::text, r."Entidad"::text, r."Criterio"::text,
                           v.modo, v.meses, NULLIF(v.tolerancia, 0), v.bloquea,
                           r."AmbitoDocumento"::text, p."Tipo"::text, r."SePideA"::text, r."TiposContratacion",
                           v.modo_adicional, v.meses_adicional,
                           CASE WHEN r."Entidad" = 'Trabajador' AND r."NivelOrigen" <> 'N1' THEN
                               COALESCE((SELECT pg_catalog.array_agg(DISTINCT e."SujetoId" ORDER BY e."SujetoId")
                                           FROM public."ExcepcionesRequisito" e
                                           JOIN public."Trabajadores" t ON t."TenantId" = v_tec AND t."Id" = e."SujetoId"
                                          WHERE e."TenantId" = c."TenantId" AND e."ContratoAccesoId" = c."Id"
                                            AND e."RequisitoId" = r."Id" AND NOT e."EstaEliminado"
                                            AND e."VigenteDesde" <= v_hoy AND (e."VigenteHasta" IS NULL OR v_hoy <= e."VigenteHasta")),
                                        '{}'::uuid[])
                           ELSE '{}'::uuid[] END,
                           -- Solo texto («también vale», 2026-12-03): los tipos de sus equivalencias activas además del suyo.
                           COALESCE((SELECT pg_catalog.array_agg(DISTINCT tq."Nombre"::text ORDER BY tq."Nombre"::text)
                                       FROM public."EquivalenciasDocumentales" eq
                                       JOIN public."TiposDocumento" tq ON tq."TenantId" = eq."TenantId" AND tq."Id" = eq."TipoDocumentoId"
                                      WHERE eq."TenantId" = r."TenantId" AND eq."RequisitoId" = r."Id" AND eq."Activa" AND NOT eq."EstaEliminado"
                                        AND eq."TipoDocumentoId" <> r."TipoDocumentoId"),
                                    '{}'::text[])
                      FROM c
                      JOIN public."Tenants" tn ON tn."Id" = c."TenantId"
                      JOIN public."Centros" ce ON ce."TenantId" = c."TenantId" AND ce."Id" = c."CentroId"
                      JOIN public."Empresas" ec ON ec."TenantId" = c."TenantId" AND ec."Id" = c."ClienteEmpresarialId"
                      JOIN public."PlantillasRequisitos" p
                        ON p."TenantId" = c."TenantId"
                       AND p."Activa" AND NOT p."EstaEliminado"
                       AND ((p."Tipo" = 'DeCentro' AND p."CentroId" = c."CentroId")
                            OR (p."Tipo" = 'ExigenciasClienteEmpresarial' AND p."ClienteEmpresarialId" = c."ClienteEmpresarialId")
                            OR (p."Tipo" = 'PorActividad' AND EXISTS (
                                    SELECT 1 FROM public."ActividadesContrato" ac
                                     WHERE ac."TenantId" = c."TenantId" AND ac."ContratoAccesoId" = c."Id"
                                       AND ac."ActividadId" = p."ActividadId" AND NOT ac."EstaEliminado"))
                            OR (p."Tipo" = 'PorRiesgo' AND EXISTS (
                                    SELECT 1 FROM public."RiesgosContrato" rc
                                     WHERE rc."TenantId" = c."TenantId" AND rc."ContratoAccesoId" = c."Id"
                                       AND rc."RiesgoId" = p."RiesgoId" AND rc."Validado" AND NOT rc."EstaEliminado")))
                      JOIN public."RequisitosPlantilla" r
                        ON r."TenantId" = p."TenantId" AND r."PlantillaId" = p."Id" AND r."Activo"
                      JOIN public."TiposDocumento" td ON td."TenantId" = r."TenantId" AND td."Id" = r."TipoDocumentoId"
                      LEFT JOIN LATERAL (
                          SELECT a."Id", a."ModoVigencia"::text AS "ModoVigencia", a."VigenciaMeses", a."ToleranciaDias",
                                 a."BloqueaAcceso", a."NivelOrigenRequisito"::text AS "NivelOrigenRequisito"
                            FROM public."AjustesRequisitoContrato" a
                           WHERE a."TenantId" = c."TenantId" AND a."ContratoAccesoId" = c."Id"
                             AND a."Clase" = 'Modificar' AND a."RequisitoId" = r."Id" AND NOT a."EstaEliminado"
                             AND a."VigenteDesde" <= v_hoy AND (a."VigenteHasta" IS NULL OR v_hoy <= a."VigenteHasta")
                           ORDER BY a."Id"
                           LIMIT 1) a ON true
                      CROSS JOIN LATERAL (
                          SELECT COALESCE(a."ModoVigencia", r."ModoVigencia"::text) AS modo,
                                 CASE WHEN a."ModoVigencia" IS NOT NULL THEN a."VigenciaMeses" ELSE r."VigenciaMeses" END AS meses
                      ) aj
                      CROSS JOIN LATERAL (
                          SELECT a."Id" IS NOT NULL
                                     AND (r."NivelOrigen" = 'N1' OR COALESCE(a."NivelOrigenRequisito" = 'N1', false)) AS es_n1,
                                 -- Relaja si la vigencia del requisito es al menos tan exigente como la del ajuste y no al revés
                                 -- (VigenciaNivel.AlMenosTanExigenteQue).
                                 (aj.modo = 'SinVencimiento'
                                     OR (r."ModoVigencia" = aj.modo
                                         AND (aj.modo <> 'Fija' OR COALESCE(r."VigenciaMeses", 2147483647) <= COALESCE(aj.meses, 2147483647))))
                                 AND NOT (r."ModoVigencia" = 'SinVencimiento'
                                     OR (aj.modo = r."ModoVigencia"
                                         AND (aj.modo <> 'Fija' OR COALESCE(aj.meses, 2147483647) <= COALESCE(r."VigenciaMeses", 2147483647)))) AS relaja,
                                 (aj.modo, aj.meses) IS DISTINCT FROM (r."ModoVigencia"::text, r."VigenciaMeses") AS otra_vigencia
                      ) n
                      CROSS JOIN LATERAL (
                          SELECT CASE WHEN a."Id" IS NULL OR n.es_n1 THEN r."ModoVigencia"::text ELSE aj.modo END AS modo,
                                 CASE WHEN a."Id" IS NULL OR n.es_n1 THEN r."VigenciaMeses" ELSE aj.meses END AS meses,
                                 CASE WHEN n.es_n1 AND NOT n.relaja AND n.otra_vigencia THEN aj.modo END AS modo_adicional,
                                 CASE WHEN n.es_n1 AND NOT n.relaja AND n.otra_vigencia THEN aj.meses END AS meses_adicional,
                                 CASE WHEN a."Id" IS NULL THEN COALESCE(r."ToleranciaDias", 0)
                                      WHEN n.es_n1 THEN
                                          CASE WHEN r."ModoVigencia" = 'SinVencimiento' AND (n.relaja OR aj.modo = 'SinVencimiento') THEN 0
                                               ELSE LEAST(COALESCE(r."ToleranciaDias", 0), COALESCE(a."ToleranciaDias", r."ToleranciaDias", 0)) END
                                      WHEN aj.modo = 'SinVencimiento' THEN 0
                                      ELSE COALESCE(a."ToleranciaDias", r."ToleranciaDias", 0) END AS tolerancia,
                                 CASE WHEN a."Id" IS NULL THEN r."BloqueaAcceso"
                                      WHEN n.es_n1 THEN r."BloqueaAcceso" OR COALESCE(a."BloqueaAcceso", false)
                                      ELSE COALESCE(a."BloqueaAcceso", r."BloqueaAcceso") END AS bloquea
                      ) v
                     WHERE (r."Entidad" <> 'Empresa' OR c."PaisEmpresaContratista" IS NULL
                            OR (r."SePideA" = 'Nacionales' AND c."PaisEmpresaContratista" = 'ES')
                            OR (r."SePideA" = 'Extranjeros' AND c."PaisEmpresaContratista" <> 'ES')
                            OR r."SePideA" NOT IN ('Nacionales', 'Extranjeros'))
                       AND (r."NivelOrigen" = 'N1' OR NOT EXISTS (
                               SELECT 1 FROM public."ExcepcionesRequisito" e
                                WHERE e."TenantId" = c."TenantId" AND e."ContratoAccesoId" = c."Id"
                                  AND e."RequisitoId" = r."Id" AND e."SujetoId" IS NULL AND NOT e."EstaEliminado"
                                  AND e."VigenteDesde" <= v_hoy AND (e."VigenteHasta" IS NULL OR v_hoy <= e."VigenteHasta")))
                    UNION ALL
                    -- «Incluir» (NivelIncluido): N3 del contrato, sin plantilla, país, «No aplica» ni equivalencias.
                    SELECT c."Id", tn."Nombre"::text, ce."Id", ce."Nombre"::text, ec."RazonSocial"::text,
                           ai."Id", ai."TipoDocumentoId", td."Nombre"::text, ai."Entidad"::text, ai."Criterio"::text,
                           iv.modo, CASE WHEN iv.modo = 'Fija' THEN ai."VigenciaMeses" END,
                           NULLIF(CASE WHEN iv.modo = 'SinVencimiento' THEN 0 ELSE COALESCE(ai."ToleranciaDias", 0) END, 0),
                           COALESCE(ai."BloqueaAcceso", true),
                           ai."AmbitoDocumento"::text, 'ExigenciaContrato'::text, 'Todos'::text, COALESCE(ai."TiposContratacion", 15),
                           NULL::text, NULL::integer, '{}'::uuid[], '{}'::text[]
                      FROM c
                      JOIN public."Tenants" tn ON tn."Id" = c."TenantId"
                      JOIN public."Centros" ce ON ce."TenantId" = c."TenantId" AND ce."Id" = c."CentroId"
                      JOIN public."Empresas" ec ON ec."TenantId" = c."TenantId" AND ec."Id" = c."ClienteEmpresarialId"
                      JOIN public."AjustesRequisitoContrato" ai
                        ON ai."TenantId" = c."TenantId" AND ai."ContratoAccesoId" = c."Id"
                      JOIN public."TiposDocumento" td ON td."TenantId" = ai."TenantId" AND td."Id" = ai."TipoDocumentoId"
                      CROSS JOIN LATERAL (SELECT COALESCE(ai."ModoVigencia"::text, 'LaPoneElDocumento') AS modo) iv
                     WHERE ai."Clase" = 'Incluir' AND ai."TipoDocumentoId" IS NOT NULL AND ai."Entidad" IS NOT NULL
                       AND NOT ai."EstaEliminado"
                       AND ai."VigenteDesde" <= v_hoy AND (ai."VigenteHasta" IS NULL OR v_hoy <= ai."VigenteHasta")
                     ORDER BY 1, 16, 8, 6;
            END;
            $$;
            REVOKE ALL ON FUNCTION public.app_inbound_tec_requerimientos() FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;
            GRANT EXECUTE ON FUNCTION public.app_inbound_tec_requerimientos() TO cae_app_runtime;
            """;

        // Falla al aplicar, antes de tocar nada, si el texto no tiene exactamente un filtro por contrato: un reemplazo que no
        // hiciera nada devolvería al Tenant TEC los contratos en los que ya no participa.
        private static string PorParticipacion(string sql)
        {
            var filtro = LecturaInboundPorParticipacion.FiltroPorContrato;
            var primera = sql.IndexOf(filtro, System.StringComparison.Ordinal);
            if (primera < 0 || sql.IndexOf(filtro, primera + filtro.Length, System.StringComparison.Ordinal) >= 0)
                throw new System.InvalidOperationException($"Se esperaba una sola aparición de «{filtro}».");
            return sql.Remove(primera, filtro.Length).Insert(primera, LecturaInboundPorParticipacion.ParticipacionVigenteDelTenantTec);
        }

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(RedefineFuncionRequerimientosTec);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(AlineaLecturaRequerimientosTecConCapas.RedefineFuncionRequerimientosTec);
        }
    }
}
