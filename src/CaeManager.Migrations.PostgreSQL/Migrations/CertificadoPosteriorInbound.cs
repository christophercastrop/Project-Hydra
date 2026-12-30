namespace CaeManager.Migrations.PostgreSQL.Migrations;

/// <summary>
/// Punto 6. Auxiliar de la migración sin cambio de modelo. Sustituye la decisión global por una por original.
/// Solo el propietario puede invocarla, desde el predicado común a listado, apertura, descarga y aceptación.
/// El visto bueno de protección de datos requiere otra revisión del código. No hay opción de sesión para activarla.
/// </summary>
public static class CertificadoPosteriorInbound
{
    private const string Nombre = "public.app_inbound_certificado_aptitud_sin_pedir";
    private const string Firma = Nombre + "(uuid, uuid, uuid, uuid, uuid, date)";
    private const string Antes = Nombre + "()";
    private const string Despues = "CASE WHEN td.\"SoloConclusionAptitud\" THEN " + Nombre
        + "(p_tenant, p_lector, p_contrato, p_centro, d.\"TrabajadorId\", d.\"FechaEmision\") ELSE false END";

    public static string Aplicar => Sustituir(Antes, Despues, Firma, Crear, Antes);

    public static string Revertir => Sustituir(Despues, Antes, Antes, """
        CREATE FUNCTION public.app_inbound_certificado_aptitud_sin_pedir()
            RETURNS boolean LANGUAGE sql IMMUTABLE SET search_path TO 'pg_catalog', 'pg_temp'
            AS $$ SELECT false $$;
        """, Firma);

    private static string Sustituir(string origen, string destino, string nueva, string crear, string anterior) =>
        (PropietarioFuncionesInbound.Comprobar + "\n" + $$"""
        {{crear}}
        REVOKE ALL ON FUNCTION {{nueva}} FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
        DO $cambio$
        DECLARE
            lectura regprocedure := 'public.app_inbound_documentos_del_contrato(uuid, uuid, uuid, uuid)'::regprocedure;
            definicion text := pg_catalog.pg_get_functiondef(lectura);
            ancla text := '{{origen}}';
        BEGIN
            IF (length(definicion) - length(replace(definicion, ancla, ''))) / length(ancla) <> 1
               OR EXISTS (SELECT FROM pg_catalog.pg_proc WHERE oid IN (lectura, '{{anterior}}'::regprocedure)
                           AND proowner <> current_user::regrole) THEN
                RAISE EXCEPTION 'No se reconoce la lectura Inbound del propietario de la migración.';
            END IF;
            EXECUTE replace(definicion, ancla, '{{destino}}');
        END
        $cambio$;
        DROP FUNCTION {{anterior}};
        """).ReplaceLineEndings("\n");

    private const string Crear = """
        CREATE FUNCTION public.app_inbound_certificado_aptitud_sin_pedir(
            p_tec uuid, p_tce uuid, p_contrato uuid, p_centro uuid, p_persona uuid, p_emision date)
        RETURNS boolean LANGUAGE plpgsql STABLE STRICT SECURITY INVOKER
        SET search_path TO 'pg_catalog', 'pg_temp'
        AS $certificado$
        DECLARE
            autorizado_dpd constant boolean := false;
            hoy date := (pg_catalog.statement_timestamp() AT TIME ZONE 'Europe/Madrid')::date;
        BEGIN
            -- Tampoco se utiliza como oráculo desde las señales del Tenant propietario del original.
            -- La asignación usa el día de la transacción. Si una espera cambia de día, exigir otra lectura.
            IF NOT autorizado_dpd OR public.app_ctx_tenant_id() IS DISTINCT FROM p_tce
               OR public.app_ctx_usuario_id() IS NULL OR p_tec = p_tce
               OR hoy<>(pg_catalog.now() AT TIME ZONE 'Europe/Madrid')::date
               OR hoy<>(pg_catalog.clock_timestamp() AT TIME ZONE 'Europe/Madrid')::date THEN
                RETURN false;
            END IF;

            -- La lista pasa por aquí una vez por certificado. Evitar la resolución de capas si ni siquiera
            -- hay una conclusión negativa anterior. El predicado completo vuelve a comprobarla más abajo.
            IF NOT EXISTS (SELECT FROM public."EvidenciasInbound" e
                            WHERE e."TenantId"=p_tce AND e."TenantOrigenId"=p_tec AND e."TrabajadorOrigenId"=p_persona
                              AND NOT e."EstaEliminado" AND e."SoloConclusionAptitud" AND e."ConclusionAptitud"='NoApto'
                              AND e."FechaEmision"<p_emision AND (e."FechaVencimiento" IS NULL OR hoy<=e."FechaVencimiento")) THEN
                RETURN false;
            END IF;

            RETURN EXISTS (
            WITH RECURSIVE contratos AS MATERIALIZED (
                -- Los contratos históricos aportan conclusiones, incluso finalizados. La cartera se determina
                -- por Cliente empresarial. Nunca intervienen los de otro Cliente empresarial o Centro de Trabajo.
                SELECT c."Id" AS id, c."ClienteEmpresarialId" AS cliente, c."FechaInicio" AS inicio,
                       c."OrdenAltaRequisitos" AS alta, least(hoy,c."FechaFin",c."FechaCierreReal") AS limite,
                       c."Estado" = 'Activo' AND c."FechaInicio" <= hoy
                         AND hoy <= least(hoy,c."FechaFin",c."FechaCierreReal")
                         AND (SELECT count(*) FROM public."ParticipacionesContratoAcceso" p
                               WHERE p."TenantId"=p_tce AND p."ContratoAccesoId"=c."Id" AND NOT p."EstaEliminado"
                                 AND p."TenantContratistaId"=p_tec AND p."FechaAlta"<=hoy
                                 AND (p."Estado"='Activa' OR p."Estado"='Retirada' AND hoy<p."FechaRetirada"))=1 AS vigente
                  FROM public."ContratosAcceso" destino
                  JOIN public."ContratosAcceso" c ON c."TenantId"=destino."TenantId" AND c."CentroId"=destino."CentroId"
                   AND c."ClienteEmpresarialId"=destino."ClienteEmpresarialId" AND NOT c."EstaEliminado"
                 WHERE destino."TenantId"=p_tce AND destino."Id"=p_contrato AND destino."CentroId"=p_centro
                   AND NOT destino."EstaEliminado"
            ), asignados AS MATERIALIZED (
                SELECT c.id FROM contratos c
                  JOIN public.app_inbound_tce_asignaciones_confirmadas(p_tec,p_centro,p_persona) a(persona,contrato,centro)
                    ON a.contrato=c.id AND a.persona=p_persona AND a.centro=p_centro
                 WHERE c.vigente
            ), evidencias AS MATERIALIZED (
                SELECT e."Id" AS id, e."ContratoAccesoId" AS contrato, e."TipoDocumentoId" AS tipo,
                       e."Estado"='Aceptada' AS aceptada, e."CorrigeEvidenciaId" AS corrige,
                       e."FechaEmision" AS emision, e."FechaVencimiento" AS vence, e."SubidoEnUtc" AS subida,
                       CASE WHEN e."SoloConclusionAptitud" THEN e."ConclusionAptitud" END AS conclusion
                  FROM public."EvidenciasInbound" e JOIN contratos c ON c.id=e."ContratoAccesoId"
                 WHERE e."TenantId"=p_tce AND e."TenantOrigenId"=p_tec AND e."TrabajadorOrigenId"=p_persona
                   AND NOT e."EstaEliminado"
            ), cadena AS (
                -- EvidenciaValorable.MarcarEnCorreccion. Una corrección aceptada termina la cadena.
                SELECT id AS raiz, id, aceptada FROM evidencias WHERE conclusion='NoApto' AND NOT aceptada
                UNION
                SELECT c.raiz, e.id, e.aceptada FROM cadena c JOIN evidencias e ON e.corrige=c.id
            ), negativos AS MATERIALIZED (
                SELECT e.*, max(e.emision) OVER (PARTITION BY e.tipo) AS ultimo
                  FROM evidencias e
                 WHERE e.conclusion='NoApto' AND (e.aceptada OR NOT EXISTS (
                     SELECT FROM cadena c WHERE c.raiz=e.id AND c.aceptada
                        AND NOT EXISTS (SELECT FROM evidencias s WHERE s.corrige=c.id)))
            ), candidatos AS MATERIALIZED (
                -- La marca del original se comprueba en documentos_del_contrato. La conclusión transcrita
                -- conserva su marca aunque el catálogo del Cliente empresarial cambie después.
                SELECT n.* FROM negativos n
                 WHERE p_emision > n.ultimo AND (n.vence IS NULL OR hoy<=n.vence)
                   AND EXISTS (SELECT FROM asignados WHERE id=p_contrato)
                   AND EXISTS (SELECT FROM asignados a JOIN evidencias e ON e.contrato=a.id
                                WHERE e.aceptada OR EXISTS (SELECT FROM negativos b WHERE b.id=e.id))
            ), favorables AS (
                -- ConclusionesAceptadasAsync. Una participación anulada no deja corte.
                SELECT e.* FROM evidencias e
                 WHERE e.aceptada AND e.conclusion IN ('Apto','AptoConRestricciones')
                   AND (SELECT bool_and(p."TratamientoCorte" IS NULL OR
                                        (e.subida > p."CorteRequisitosEnUtc") IS TRUE)
                          FROM public."ParticipacionesContratoAcceso" p
                         WHERE p."TenantId"=p_tce AND p."ContratoAccesoId"=e.contrato
                           AND p."TenantContratistaId"=p_tec AND NOT p."EstaEliminado" AND p."Estado"<>'Anulada')
            ),
        """ + "\n" + Capas + "\n" + Vigencias + "\n" + Decision;

    // La edición efectiva es la del alta. El Perfil del Trabajador solo añade niveles actuales, no históricos.
    private const string Capas = """
            perfiles AS MATERIALIZED (
                SELECT a.id, corregido."Id" AS correccion, corregido."PuestoId" AS puesto,
                       corregido."ActividadIds" AS actividades, corregido."RiesgoIds" AS riesgos,
                       declarado."CodigoPuesto" AS codigo, declarado."CodigosActividades" AS cod_actividades,
                       declarado."CodigosRiesgos" AS cod_riesgos
                  FROM asignados a
                  JOIN LATERAL public.app_inbound_lectura_del_contrato(p_tce,a.id,hoy) permiso
                    ON permiso.tenant_contratista=p_tec AND permiso.centro_id=p_centro
                  JOIN LATERAL (
                      SELECT d.* FROM public."PerfilesTrabajador" d
                       WHERE d."TenantId"=p_tec AND d."TrabajadorId"=p_persona AND d."VigenteDesde"<=hoy
                       ORDER BY d."VigenteDesde" DESC LIMIT 1
                  ) declarado ON true
                  LEFT JOIN LATERAL (
                      SELECT k.* FROM public."CorreccionesPerfilTrabajador" k
                       WHERE k."TenantId"=p_tce AND k."ContratoAccesoId"=a.id
                         AND k."TenantOrigenId"=p_tec AND k."TrabajadorOrigenId"=p_persona AND k."VigenteDesde"<=hoy
                       ORDER BY k."Revision" DESC LIMIT 1
                  ) corregido ON NOT corregido."Retirada"
            ), individuales AS (
                SELECT f.id, p."Id" AS plantilla FROM perfiles f
                  JOIN public."PlantillasRequisitos" p ON p."TenantId"=p_tce AND p."Activa" AND NOT p."EstaEliminado"
                   AND CASE WHEN f.correccion IS NOT NULL THEN
                       (p."Tipo"='PorPuesto' AND p."PuestoId"=f.puesto)
                       OR (p."Tipo"='PorActividad' AND p."ActividadId"=ANY(f.actividades))
                       OR (p."Tipo"='PorRiesgo' AND p."RiesgoId"=ANY(f.riesgos))
                   ELSE
                       (p."Tipo"='PorPuesto' AND EXISTS (SELECT FROM public."CatalogoPuestos" cp
                            WHERE cp."Id"=p."PuestoId" AND cp."Activo" AND cp."Codigo"=f.codigo))
                       OR (p."Tipo"='PorActividad' AND EXISTS (SELECT FROM public."CatalogoActividades" ca
                            WHERE ca."Id"=p."ActividadId" AND ca."Activa" AND ca."Codigo"=ANY(f.cod_actividades)))
                       OR (p."Tipo"='PorRiesgo' AND EXISTS (SELECT FROM public."CatalogoRiesgos" cr
                            WHERE cr."Id"=p."RiesgoId" AND cr."Activo" AND cr."Codigo"=ANY(f.cod_riesgos)))
                   END
            ), plantillas AS (
                SELECT c.id, p."Id" AS plantilla, c.inicio AS desde, c.limite AS dia, false AS individual
                  FROM contratos c JOIN public."PlantillasRequisitos" p ON p."TenantId"=p_tce
                 WHERE (p."Tipo"='DeCentro' AND p."CentroId"=p_centro)
                    OR (p."Tipo"='ExigenciasClienteEmpresarial' AND p."ClienteEmpresarialId"=c.cliente)
                    OR (p."Tipo"='PorRiesgo' AND EXISTS (
                        SELECT FROM public."RiesgosContrato" r WHERE r."TenantId"=p_tce AND r."ContratoAccesoId"=c.id
                           AND r."RiesgoId"=p."RiesgoId" AND r."Validado" AND NOT r."EstaEliminado"))
                UNION ALL
                SELECT c.id, p."Id", greatest(c.inicio,a."VigenteDesde"), least(c.limite,a."VigenteHasta"), false
                  FROM contratos c JOIN public."ActividadesContrato" a ON a."TenantId"=p_tce AND a."ContratoAccesoId"=c.id
                  JOIN public."PlantillasRequisitos" p ON p."TenantId"=p_tce AND p."Tipo"='PorActividad'
                   AND p."ActividadId"=a."ActividadId"
                 WHERE NOT a."EstaEliminado" AND (a."CerradaEnUtc" IS NULL OR a."VigenteHasta" IS NOT NULL)
                UNION ALL
                SELECT i.id, i.plantilla, hoy, hoy, true FROM individuales i
            ), capas AS MATERIALIZED (
                SELECT c.id AS contrato, r."Id" AS requisito, r."TipoDocumentoId" AS tipo, a.dia, a.individual,
                       NOT (p."Activa" AND requisito_actual."Activo") AS retirado,
                       r."NivelOrigen"='N1' AS legal, r."ModoVigencia" AS modo, r."VigenciaMeses" AS meses,
                       r."BloqueaAcceso" AS bloquea,
                       CASE WHEN r."AnadidoEnUtc" IS NOT NULL THEN (r."AnadidoEnUtc" AT TIME ZONE 'Europe/Madrid')::date<=a.dia
                            WHEN (r."CreadoEnUtc" AT TIME ZONE 'Europe/Madrid')::date<=a.dia THEN true END AS pedido,
                       r."NivelOrigen"<>'N1' AND EXISTS (
                           SELECT FROM public."ExcepcionesRequisito" x
                            WHERE x."TenantId"=p_tce AND x."ContratoAccesoId"=c.id AND x."RequisitoId"=r."Id"
                              AND (x."SujetoId" IS NULL OR x."SujetoId"=p_persona) AND NOT x."EstaEliminado"
                              AND x."VigenteDesde"<=hoy AND (x."VigenteHasta" IS NULL OR hoy<=x."VigenteHasta")
                       ) AS exento
                  FROM plantillas a JOIN contratos c ON c.id=a.id
                  JOIN public."PlantillasRequisitos" p ON p."TenantId"=p_tce AND p."Id"=a.plantilla AND NOT p."EstaEliminado"
                  JOIN public."RequisitosPlantilla" requisito_actual ON requisito_actual."TenantId"=p_tce AND requisito_actual."PlantillaId"=a.plantilla
                  CROSS JOIN LATERAL pg_catalog.jsonb_populate_record(requisito_actual, COALESCE((
                      SELECT ed.foto
                        FROM (SELECT x.foto, x.posicion, max(x.posicion)
                                     FILTER (WHERE (x.foto ->> 'TambienExistentes')::boolean) OVER () AS ultima_general
                                FROM pg_catalog.jsonb_array_elements(requisito_actual."HistorialEdiciones") WITH ORDINALITY AS x(foto,posicion)) ed
                       WHERE ed.posicion>COALESCE(ed.ultima_general,0) AND (ed.foto ->> 'HastaAltaInclusive')::bigint>=c.alta
                       ORDER BY ed.posicion LIMIT 1), '{}'::jsonb)) r
                 WHERE r."Entidad"='Trabajador' AND a.desde<=c.limite
            ), ajustes AS MATERIALIZED (
                SELECT a.*, least(c.limite,a."VigenteHasta") AS dia
                  FROM contratos c JOIN public."AjustesRequisitoContrato" a ON a."TenantId"=p_tce AND a."ContratoAccesoId"=c.id
                 WHERE NOT a."EstaEliminado" AND a."AnuladoEnUtc" IS NULL AND a."VigenteDesde"<=c.limite
            ), cobertura AS (
                SELECT n.id, c.*, c.tipo=n.tipo AS directa, eq.activa, eq.anterior, eq.retirada
                  FROM candidatos n JOIN capas c ON c.contrato IN (n.contrato,p_contrato)
                       OR c.contrato IN (SELECT id FROM asignados)
                  CROSS JOIN LATERAL (
                      SELECT coalesce(bool_or(e."Activa"),false) AS activa,
                             coalesce(bool_or(e."Activa" AND (e."CreadoEnUtc" AT TIME ZONE 'Europe/Madrid')::date<=c.dia),false) AS anterior,
                             coalesce(bool_or(NOT e."Activa"),false) AS retirada
                        FROM public."EquivalenciasDocumentales" e
                       WHERE e."TenantId"=p_tce AND e."RequisitoId"=c.requisito AND e."TipoDocumentoId"=n.tipo
                         AND NOT e."EstaEliminado"
                  ) eq
                 WHERE c.tipo=n.tipo OR eq.activa OR eq.retirada
            ), sin_exencion AS (
                -- Q12. Otra asignación confirmada puede eximir. Una exención por equivalencia no quita
                -- un certificado que el contrato de origen pedía directamente.
                SELECT n.* FROM candidatos n
                 WHERE NOT EXISTS (
                    -- LecturaPerfilAsignadoEnBase no permite valorar un código que no puede traducirse.
                    SELECT FROM perfiles f WHERE f.correccion IS NULL AND (
                        NOT EXISTS (SELECT FROM public."CatalogoPuestos" p WHERE p."Activo" AND p."Codigo"=f.codigo)
                        OR EXISTS (SELECT FROM unnest(f.cod_actividades) x WHERE NOT EXISTS (
                            SELECT FROM public."CatalogoActividades" a WHERE a."Activa" AND a."Codigo"=x))
                        OR EXISTS (SELECT FROM unnest(f.cod_riesgos) x WHERE NOT EXISTS (
                            SELECT FROM public."CatalogoRiesgos" r WHERE r."Activo" AND r."Codigo"=x))))
                   AND NOT EXISTS (
                    SELECT FROM cobertura x JOIN asignados a ON a.id=x.contrato
                     WHERE x.id=n.id AND x.dia=hoy AND NOT x.retirado AND x.exento
                       AND (x.directa OR x.activa AND NOT EXISTS (
                           SELECT FROM cobertura d WHERE d.id=n.id AND d.contrato=n.contrato
                              AND NOT d.individual AND d.directa AND d.pedido IS NOT FALSE
                           UNION ALL
                           SELECT FROM ajustes i WHERE i."ContratoAccesoId"=n.contrato AND i."Clase"='Incluir'
                              AND i."TipoDocumentoId"=n.tipo)))
            ),
        """;

    // UltimaVezPedido, VigenciasEn y SoloLoQueEndurece. Se evalúan las dos hipótesis sobre altas sin fecha.
    private const string Vigencias = """
            niveles AS (
                SELECT c.id, c.contrato, c.dia, c.retirado,
                       c.dia=hoy AND NOT c.retirado AND NOT c.exento AND (c.directa OR c.activa) AS actual,
                       NOT c.individual AND c.pedido IS NOT FALSE
                         AND (c.directa OR c.activa AND (c.anterior OR c.retirada)) AS historico,
                       c.pedido IS NULL AS sin_fecha,
                       c.pedido IS NULL OR NOT c.directa AND NOT c.anterior AS duda,
                       CASE WHEN base.n1 THEN c.bloquea OR coalesce(m."BloqueaAcceso",false)
                            ELSE coalesce(m."BloqueaAcceso",c.bloquea) END AS bloquea, v.modo, v.meses
                  FROM cobertura c
                  LEFT JOIN ajustes m ON m."ContratoAccesoId"=c.contrato AND m."RequisitoId"=c.requisito
                   AND m."Clase"='Modificar' AND c.dia BETWEEN m."VigenteDesde" AND m.dia
                  CROSS JOIN LATERAL (SELECT c.legal OR coalesce(m."NivelOrigenRequisito"='N1',false) AS n1) base
                  CROSS JOIN LATERAL (
                      SELECT c.modo, c.meses WHERE m."ModoVigencia" IS NULL OR base.n1
                      UNION ALL
                      SELECT m."ModoVigencia", m."VigenciaMeses" WHERE m."ModoVigencia" IS NOT NULL AND
                          (NOT base.n1 OR m."ModoVigencia"<>'SinVencimiento' AND
                           (c.modo<>'Fija' OR m."ModoVigencia"<>'Fija' OR m."VigenciaMeses"<=c.meses))
                      UNION ALL
                      SELECT j."ModoVigencia", j."VigenciaMeses" FROM ajustes j
                       WHERE c.retirado AND j."ContratoAccesoId"=c.contrato AND j."RequisitoId"=c.requisito
                         AND j."Clase"='Modificar' AND j."VigenteHasta"<c.dia AND j."ModoVigencia" IS NOT NULL
                  ) v
                 WHERE c.directa OR c.activa
                UNION ALL
                SELECT n.id, i."ContratoAccesoId", i.dia, false, i.dia=hoy, true, false, false,
                       i."BloqueaAcceso", i."ModoVigencia", i."VigenciaMeses"
                  FROM sin_exencion n JOIN ajustes i ON i."TipoDocumentoId"=n.tipo AND i."Clase"='Incluir'
                   AND i."Entidad"='Trabajador' AND i."ContratoAccesoId" IN (p_contrato,n.contrato)
            ), historicos AS (
                SELECT v.*, h.contar, max(v.dia) FILTER (WHERE NOT v.retirado AND NOT v.duda)
                       OVER (PARTITION BY v.id,v.contrato,h.contar) AS ultimo
                  FROM niveles v CROSS JOIN (VALUES (true),(false)) h(contar)
                 WHERE v.historico AND (h.contar OR NOT v.sin_fecha)
            ), ultimos AS (
                SELECT * FROM historicos
                 WHERE ultimo IS NULL OR CASE WHEN retirado THEN ultimo<hoy WHEN duda THEN dia>=ultimo ELSE dia=ultimo END
            ), opciones AS (
                SELECT n.*, h.contar,
                       CASE WHEN EXISTS (SELECT FROM niveles v WHERE v.id=n.id AND v.contrato=p_contrato AND v.actual)
                                 THEN 'actual'
                            WHEN EXISTS (SELECT FROM ultimos u WHERE u.id=n.id AND u.contrato=n.contrato AND u.contar=h.contar)
                                 THEN 'origen'
                            WHEN EXISTS (SELECT FROM ultimos u WHERE u.id=n.id AND u.contrato=p_contrato AND u.contar=h.contar)
                                 THEN 'destino'
                            WHEN EXISTS (SELECT FROM cobertura c WHERE c.id=n.id AND c.contrato IN (p_contrato,n.contrato)
                                         AND c.retirada AND NOT c.individual AND (c.pedido OR h.contar AND c.pedido IS NULL))
                                 THEN 'retirada'
                            ELSE 'documento' END AS medida
                  FROM sin_exencion n CROSS JOIN (VALUES (true),(false)) h(contar)
                 WHERE NOT EXISTS (SELECT FROM niveles v WHERE v.id=n.id AND v.contrato=p_contrato AND v.actual AND v.bloquea)
            ), medidas AS (
                SELECT o.id, o.contar, v.modo, v.meses FROM opciones o JOIN niveles v ON v.id=o.id
                 WHERE o.medida='actual' AND v.contrato=p_contrato AND v.actual
                UNION ALL
                SELECT o.id, o.contar, u.modo, u.meses FROM opciones o JOIN ultimos u ON u.id=o.id AND u.contar=o.contar
                 WHERE o.medida IN ('origen','destino') AND u.contrato=CASE WHEN o.medida='origen' THEN o.contrato ELSE p_contrato END
                UNION ALL
                SELECT id, contar, 'LaPoneElDocumento', NULL::integer FROM opciones WHERE medida='documento'
            ),
        """;

    // Sin tolerancia. El «No apto» basta con que siga con alguna vigencia. El favorable necesita todas.
    private const string Decision = """
            valoracion AS (
                SELECT o.id, o.contar,
                       EXISTS (SELECT FROM medidas m WHERE m.id=o.id AND m.contar=o.contar
                                AND (m.modo<>'Fija' OR o.emision + pg_catalog.make_interval(months => m.meses)>=hoy)) AS sigue,
                       o.medida<>'retirada' AND EXISTS (
                           SELECT FROM favorables f WHERE f.tipo=o.tipo AND f.emision>o.ultimo
                              AND (f.vence IS NULL OR hoy<=f.vence)
                              AND NOT EXISTS (
                                  SELECT FROM medidas m WHERE m.id=o.id AND m.contar=o.contar
                                     AND (m.modo='Fija' AND f.emision + pg_catalog.make_interval(months => m.meses)<hoy
                                          OR m.modo='LaPoneElDocumento' AND f.vence IS NULL))) AS relevado
                  FROM opciones o
            )
            SELECT FROM valoracion contando JOIN valoracion omitiendo ON omitiendo.id=contando.id
             WHERE contando.contar AND NOT omitiendo.contar AND NOT contando.relevado
               AND (contando.sigue OR omitiendo.sigue AND NOT omitiendo.relevado)
            );
        END
        $certificado$;
        """;
}
