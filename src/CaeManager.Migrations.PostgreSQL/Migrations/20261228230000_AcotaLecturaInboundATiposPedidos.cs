using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>
    /// La lectura entre Tenants de Inbound se limita a los tipos de documento que pide el contrato de acceso.
    /// <list type="bullet">
    /// <item><c>app_inbound_tipos_pedidos_del_contrato</c> (auxiliar, sin EXECUTE para nadie más que su propietario) devuelve,
    /// por entidad, el nombre normalizado de cada tipo que el contrato pide en una fecha: el de sus requisitos, el de sus
    /// equivalencias activas y el de sus «Incluir», con los Trabajadores a los que un «No aplica» se lo quita. Es la regla de
    /// <c>ResolucionRequisitosPorCapas</c> y <c>app_inbound_tec_requerimientos</c>;
    /// <c>RequerimientosTecParidadConResolucionPorCapasTests</c> vigila que no se separen. Un tipo archivado no pide.</item>
    /// <item><c>app_inbound_documentos_del_contrato</c> exige además que el tipo del Documento sea uno de esos para su sujeto.
    /// Se cruza por nombre, sin mayúsculas ni espacios de los extremos, como <c>CatalogoValidacionInbound</c>: cada Tenant tiene
    /// su catálogo. Un contrato que no pide nada no da ninguno.</item>
    /// <item><c>app_inbound_certificado_aptitud_sin_pedir</c> dice si el certificado de aptitud se lee aunque el contrato no lo
    /// pida. Es el único punto que lo decide, para la base y para la aplicación, y nace en <c>false</c>: se lee solo si se pide.
    /// Cambiarlo es volver a crear esa función.</item>
    /// </list>
    /// No toca datos: las evidencias y sus copias son del Tenant TCE y se siguen viendo. El Down quita la condición, y con ella
    /// la lectura vuelve a ser la de antes: no se ejecuta sin decidirlo.
    /// </summary>
    public partial class AcotaLecturaInboundATiposPedidos : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(PropietarioFuncionesInbound.Comprobar);
            migrationBuilder.Sql(CrearCertificadoSinPedir.ReplaceLineEndings("\n"));
            migrationBuilder.Sql(CrearTiposPedidosDelContrato.ReplaceLineEndings("\n"));
            migrationBuilder.Sql(Reescritura(DocumentosDelContrato, UltimaCondicionDeTipo, UltimaCondicionDeTipo + SoloTiposPedidos));
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(PropietarioFuncionesInbound.Comprobar);
            // En este orden: mientras la función de lectura las llame, quitar las auxiliares dejaría la lectura en error.
            migrationBuilder.Sql(Reescritura(DocumentosDelContrato, UltimaCondicionDeTipo + SoloTiposPedidos, UltimaCondicionDeTipo));
            migrationBuilder.Sql("DROP FUNCTION public.app_inbound_tipos_pedidos_del_contrato(uuid, uuid, date);");
            migrationBuilder.Sql("DROP FUNCTION public.app_inbound_certificado_aptitud_sin_pedir();");
        }

        // No mira el estado, la vigencia ni la participación del contrato: eso ya lo decide quien llega a la función de lectura.
        // Sin SECURITY DEFINER: solo la llaman funciones que ya se ejecutan como su propietario.
        private const string CrearTiposPedidosDelContrato = """
            CREATE FUNCTION public.app_inbound_tipos_pedidos_del_contrato(p_lector uuid, p_contrato uuid, p_hoy date)
                RETURNS TABLE(entidad text, nombre_normalizado text, sujetos_exentos uuid[])
                LANGUAGE sql STABLE
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
              WITH c AS (
                  SELECT k."Id", k."TenantId", k."CentroId", k."ClienteEmpresarialId", k."PaisEmpresaContratista", k."FechaInicio", k."OrdenAltaRequisitos"
                    FROM public."ContratosAcceso" k
                   WHERE k."TenantId" = p_lector AND k."Id" = p_contrato AND NOT k."EstaEliminado"
              ), requisitos AS (
                  SELECT r."Id", r."TenantId", r."Entidad"::text AS entidad, td."Nombre"::text AS nombre,
                         CASE WHEN r."Entidad" = 'Trabajador' AND r."NivelOrigen" <> 'N1' THEN
                             COALESCE((SELECT array_agg(DISTINCT e."SujetoId")
                                         FROM public."ExcepcionesRequisito" e
                                        WHERE e."TenantId" = c."TenantId" AND e."ContratoAccesoId" = c."Id"
                                          AND e."RequisitoId" = r."Id" AND e."SujetoId" IS NOT NULL AND NOT e."EstaEliminado"
                                          AND e."VigenteDesde" <= p_hoy AND (e."VigenteHasta" IS NULL OR p_hoy <= e."VigenteHasta")),
                                      '{}'::uuid[])
                         ELSE '{}'::uuid[] END AS exentos
                    FROM c
                    JOIN public."PlantillasRequisitos" p
                      ON p."TenantId" = c."TenantId"
                     AND p."Activa" AND NOT p."EstaEliminado"
                     AND ((p."Tipo" = 'DeCentro' AND p."CentroId" = c."CentroId")
                          OR (p."Tipo" = 'ExigenciasClienteEmpresarial' AND p."ClienteEmpresarialId" = c."ClienteEmpresarialId")
                          OR (p."Tipo" = 'PorActividad' AND c."FechaInicio" <= p_hoy AND EXISTS (
                                  SELECT 1 FROM public."ActividadesContrato" ac
                                   WHERE ac."TenantId" = c."TenantId" AND ac."ContratoAccesoId" = c."Id"
                                     AND ac."ActividadId" = p."ActividadId" AND NOT ac."EstaEliminado"
                                     AND (ac."CerradaEnUtc" IS NULL OR ac."VigenteHasta" IS NOT NULL)
                                     AND (ac."VigenteDesde" IS NULL OR ac."VigenteDesde" <= p_hoy)
                                     AND (ac."VigenteHasta" IS NULL OR p_hoy <= ac."VigenteHasta")))
                          OR (p."Tipo" = 'PorRiesgo' AND EXISTS (
                                  SELECT 1 FROM public."RiesgosContrato" rc
                                   WHERE rc."TenantId" = c."TenantId" AND rc."ContratoAccesoId" = c."Id"
                                     AND rc."RiesgoId" = p."RiesgoId" AND rc."Validado" AND NOT rc."EstaEliminado")))
                    JOIN public."RequisitosPlantilla" vigente
                      ON vigente."TenantId" = p."TenantId" AND vigente."PlantillaId" = p."Id" AND vigente."Activo"
                    -- La edición que rige en este contrato, igual que en app_inbound_tec_requerimientos (HistorialRequisito.ParaContrato).
                    CROSS JOIN LATERAL pg_catalog.jsonb_populate_record(vigente, COALESCE((
                        SELECT ed.foto
                          FROM (SELECT x.foto, x.posicion, pg_catalog.max(x.posicion)
                                       FILTER (WHERE (x.foto ->> 'TambienExistentes')::boolean) OVER () AS ultima_general
                                  FROM pg_catalog.jsonb_array_elements(vigente."HistorialEdiciones") WITH ORDINALITY AS x(foto, posicion)) ed
                         WHERE ed.posicion > COALESCE(ed.ultima_general, 0)
                           AND (ed.foto ->> 'HastaAltaInclusive')::bigint >= c."OrdenAltaRequisitos"
                         ORDER BY ed.posicion LIMIT 1), '{}'::jsonb)) r
                    JOIN public."TiposDocumento" td
                      ON td."TenantId" = r."TenantId" AND td."Id" = r."TipoDocumentoId" AND NOT td."Archivado"
                   WHERE r."Entidad" IN ('Empresa', 'Trabajador')
                     AND (r."Entidad" <> 'Empresa' OR c."PaisEmpresaContratista" IS NULL
                          OR (r."SePideA" = 'Nacionales' AND c."PaisEmpresaContratista" = 'ES')
                          OR (r."SePideA" = 'Extranjeros' AND c."PaisEmpresaContratista" <> 'ES')
                          OR r."SePideA" NOT IN ('Nacionales', 'Extranjeros'))
                     AND (r."NivelOrigen" = 'N1' OR NOT EXISTS (
                             SELECT 1 FROM public."ExcepcionesRequisito" e
                              WHERE e."TenantId" = c."TenantId" AND e."ContratoAccesoId" = c."Id"
                                AND e."RequisitoId" = r."Id" AND e."SujetoId" IS NULL AND NOT e."EstaEliminado"
                                AND e."VigenteDesde" <= p_hoy AND (e."VigenteHasta" IS NULL OR p_hoy <= e."VigenteHasta")))
              )
              SELECT q.entidad, lower(btrim(q.nombre)), q.exentos
                FROM requisitos q
              UNION ALL
              -- El tipo del requisito ya no está archivado; tampoco puede estarlo el equivalente.
              SELECT q.entidad, lower(btrim(tq."Nombre"::text)), q.exentos
                FROM requisitos q
                JOIN public."EquivalenciasDocumentales" eq
                  ON eq."TenantId" = q."TenantId" AND eq."RequisitoId" = q."Id" AND eq."Activa" AND NOT eq."EstaEliminado"
                JOIN public."TiposDocumento" tq
                  ON tq."TenantId" = eq."TenantId" AND tq."Id" = eq."TipoDocumentoId" AND NOT tq."Archivado"
              UNION ALL
              -- «Incluir»: N3 del contrato, sin plantilla, país, «No aplica» ni equivalencias.
              SELECT ai."Entidad"::text, lower(btrim(ta."Nombre"::text)), '{}'::uuid[]
                FROM c
                JOIN public."AjustesRequisitoContrato" ai
                  ON ai."TenantId" = c."TenantId" AND ai."ContratoAccesoId" = c."Id"
                JOIN public."TiposDocumento" ta
                  ON ta."TenantId" = ai."TenantId" AND ta."Id" = ai."TipoDocumentoId" AND NOT ta."Archivado"
               WHERE ai."Clase" = 'Incluir' AND ai."Entidad" IN ('Empresa', 'Trabajador')
                 AND NOT ai."EstaEliminado" AND ai."AnuladoEnUtc" IS NULL
                 AND ai."VigenteDesde" <= p_hoy AND (ai."VigenteHasta" IS NULL OR p_hoy <= ai."VigenteHasta");
            $$;
            REVOKE ALL ON FUNCTION public.app_inbound_tipos_pedidos_del_contrato(uuid, uuid, date)
                FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
            """;

        private const string DocumentosDelContrato = "app_inbound_documentos_del_contrato(uuid, uuid, uuid, uuid)";

        // El final de la condición de sensibilidad que deja CopiaCertificadoAptitudInbound: aparece una sola vez.
        private const string UltimaCondicionDeTipo =
            "OR (td.\"SoloConclusionAptitud\" AND td.\"Nombre\" = 'Certificado de aptitud médica'))";

        private const string CrearCertificadoSinPedir = """
            CREATE FUNCTION public.app_inbound_certificado_aptitud_sin_pedir()
                RETURNS boolean
                LANGUAGE sql IMMUTABLE
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$ SELECT false $$;
            REVOKE ALL ON FUNCTION public.app_inbound_certificado_aptitud_sin_pedir()
                FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
            """;

        // El orden de los dos términos es distinto del de UltimaCondicionDeTipo a propósito: ese texto debe seguir siendo único
        // en la función.
        private const string CertificadoSinPedir =
            "(td.\"Nombre\" = 'Certificado de aptitud médica' AND td.\"SoloConclusionAptitud\" AND public.app_inbound_certificado_aptitud_sin_pedir())";

        // Los argumentos de la auxiliar no dependen del Documento.
        private const string SoloTiposPedidos = "\n                 AND (" + CertificadoSinPedir + """

                      OR EXISTS (SELECT 1
                                   FROM public.app_inbound_tipos_pedidos_del_contrato(p_lector, p_contrato,
                                            (pg_catalog.statement_timestamp() AT TIME ZONE 'Europe/Madrid')::date) q
                                  WHERE q.entidad = CASE WHEN d."TrabajadorId" IS NULL THEN 'Empresa' ELSE 'Trabajador' END
                                    AND q.nombre_normalizado = pg_catalog.lower(pg_catalog.btrim(td."Nombre"::text))
                                    AND (d."TrabajadorId" IS NULL OR NOT (d."TrabajadorId" = ANY (q.sujetos_exentos)))))
""";

        // La misma guarda de CopiaCertificadoAptitudInbound: si el texto no está exactamente una vez, la migración se detiene.
        private static string Reescritura(string funcion, string antes, string despues) => $$"""
            DO $migracion$
            DECLARE
                funcion regprocedure := 'public.{{funcion}}'::regprocedure;
                definicion text := pg_catalog.pg_get_functiondef(funcion);
                antes text := '{{antes.Replace("'", "''")}}';
            BEGIN
                IF (length(definicion) - length(replace(definicion, antes, ''))) / length(antes) <> 1 THEN
                    RAISE EXCEPTION 'No se puede reescribir de forma inequívoca la función %: se esperaba una sola vez «%».', funcion, antes;
                END IF;
                EXECUTE replace(definicion, antes, '{{despues.Replace("'", "''")}}');
            END
            $migracion$;
            """.ReplaceLineEndings("\n");
    }
}
