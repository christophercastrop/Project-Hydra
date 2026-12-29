using System;
using System.Collections.Generic;
using System.Linq;

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>
    /// SQL de qué Tenant TCE recibe un PDF que la Empresa contratista generó desde una plantilla para un Centro. No es una migración:
    /// la usa la que lo instala.
    /// <list type="bullet">
    /// <item><c>app_inbound_documentos_del_contrato</c>, por la que pasa toda lectura de un original desde otro Tenant, devuelve el PDF
    /// si no puede llevar datos del Centro (de una plantilla propia de TALVEG no se sabe: no guarda sus campos) o si el Cliente
    /// empresarial de ese Centro es el del contrato. Los dos Tenants lo registran con Ids distintos: es el mismo si coincide su
    /// identificación fiscal (<c>Empresa.Cif</c>, siempre normalizada y validada). Sin ella no se puede saber y no se devuelve.</item>
    /// <item><c>app_inbound_tec_documentos_para_otro</c> dice al Tenant TEC, con el mismo filtro, qué documentos suyos no recibe cada
    /// contrato, para que un requerimiento no cuente como entregado lo que no se lee.</item>
    /// </list>
    /// La versión que renueva ese PDF sigue la misma regla: lo normal es que sea el mismo, ya firmado.
    /// Límites: no se sabe qué lleva un PDF subido a mano sin renovar el generado, uno generado sin Centro ni el propio
    /// formulario de una plantilla que no está atada a un Centro ni a un Cliente empresarial.
    /// </summary>
    public static class GeneradosConDatosDeClienteInbound
    {
        private const string FuentesPropiasEnSql =
            "'TrabajadorNombreCompleto', 'TrabajadorDni', 'TrabajadorPuesto', 'DocumentoFechaGeneracion'";

        private const string FuentesDeEmpresaEnSql =
            "'EmpresaRazonSocial', 'EmpresaCif', 'EmpresaResponsablePrl', 'EmpresaRepresentanteLegal', 'EmpresaContactoCae'";

        /// <summary>
        /// Fuentes que nunca escriben datos del Centro. Con cualquier otra, también una futura o las que escribe una persona
        /// (<c>Manual</c> y <c>Constante</c>), el PDF puede llevarlos.
        /// </summary>
        public static IReadOnlyList<string> FuentesPropias { get; } = Lista(FuentesPropiasEnSql);

        /// <summary>
        /// En una plantilla de Trabajador, la generación las rellena con la Empresa del Centro, que puede no ser la suya. Solo son
        /// propias si la Empresa con la que se generó es la del titular.
        /// </summary>
        public static IReadOnlyList<string> FuentesDeEmpresa { get; } = Lista(FuentesDeEmpresaEnSql);

        private const string SinRenuncia = "AND NOT d.\"EsRenuncia\"";

        // Sigue la cadena de quien renueva: lo normal con un PDF que se firma es generarlo y renovarlo con el firmado. No la que creó la
        // clasificación de datos existentes (motivo 3), que enlazó documentos independientes.
        private const string DocumentosParaOtro = """

                      WITH RECURSIVE para_otro(id, siguiente) AS (
                          SELECT gd."Id", CASE WHEN gd."MotivoSustitucion" IN (1, 2) THEN gd."SustituidoPorDocumentoId" END
                            FROM public."DocumentosGenerados" g
                            JOIN public."Documentos" gd ON gd."TenantId" = g."TenantId" AND gd."Id" = g."DocumentoId"
                           WHERE g."TenantId" = p_tenant
                             AND (NOT EXISTS (SELECT 1 FROM public."PlantillasDocumentoVersion" v
                                                JOIN public."PlantillasDocumento" p ON p."TenantId" = v."TenantId" AND p."Id" = v."PlantillaDocumentoId"
                                               WHERE v."TenantId" = p_tenant AND v."Id" = g."PlantillaDocumentoVersionId"
                                                 AND p."CentroId" IS NULL AND p."ClienteId" IS NULL
                                                 AND (g."CentroId" IS NULL OR p."Origen" = 'Externa'))
                                  OR g."CentroId" IS NOT NULL
                                     AND EXISTS (SELECT 1 FROM public."PlantillasElemento" pe
                                                  WHERE pe."TenantId" = p_tenant AND pe."PlantillaDocumentoVersionId" = g."PlantillaDocumentoVersionId"
                                                    AND pe."FuenteDato" <> ALL (ARRAY[
            """ + FuentesPropiasEnSql + """
            ])
                                                    AND NOT (pe."FuenteDato" = ANY (ARRAY[
            """ + FuentesDeEmpresaEnSql + """
            ])
                                                             AND COALESCE(g."EmpresaId" = COALESCE(gd."EmpresaId", (
                                                                 SELECT t."EmpresaId" FROM public."Trabajadores" t
                                                                  WHERE t."TenantId" = p_tenant AND t."Id" = gd."TrabajadorId")), false))))
                             AND NOT EXISTS (SELECT 1 FROM public."Centros" c
                                               JOIN public."Empresas" ce ON ce."TenantId" = c."TenantId" AND ce."Id" = c."ClienteId"
                                               JOIN public."ContratosAcceso" k ON k."TenantId" = p_lector AND k."Id" = p_contrato
                                               JOIN public."Empresas" ke ON ke."TenantId" = k."TenantId" AND ke."Id" = k."ClienteEmpresarialId"
                                              WHERE c."TenantId" = p_tenant AND c."Id" = g."CentroId" AND ce."Cif" = ke."Cif")
                          UNION
                          SELECT n."Id", CASE WHEN n."MotivoSustitucion" IN (1, 2) THEN n."SustituidoPorDocumentoId" END
                            FROM para_otro a
                            JOIN public."Documentos" n ON n."TenantId" = p_tenant AND n."Id" = a.siguiente)
                      SELECT o.id FROM para_otro o
            """;

        // Con NOT EXISTS y no con NOT IN: así PostgreSQL los cruza por hash también cuando son muchos.
        private const string SinLosDeOtro = SinRenuncia + "\n     AND NOT EXISTS (SELECT 1 FROM ("
            + DocumentosParaOtro + ") otro WHERE otro.id = d.\"Id\")";

        // SECURITY DEFINER y sin parámetros: el Tenant TEC sale del contexto firmado. La RLS oculta, como debe, el Cliente empresarial
        // del Tenant TCE. Solo mira los contratos que da la lectura X-2, con su misma puerta, y devuelve identificadores que el
        // Tenant TEC ya ve: ni la identificación fiscal ni el motivo.
        private static readonly string ParaOtro = $$"""
            CREATE FUNCTION public.app_inbound_tec_documentos_para_otro()
            RETURNS TABLE("ContratoAccesoId" uuid, "DocumentoId" uuid)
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
                SELECT k0."Id", d."Id"
                  FROM public."ContratosAcceso" k0
                 CROSS JOIN LATERAL ({{DocumentosParaOtro
                .Replace("p_tenant", "v_tec", StringComparison.Ordinal)
                .Replace("p_lector", "k0.\"TenantId\"", StringComparison.Ordinal)
                .Replace("p_contrato", "k0.\"Id\"", StringComparison.Ordinal)}}) x
                  JOIN public."Documentos" d ON d."TenantId" = v_tec AND d."Id" = x.id AND NOT d."EstaEliminado"
                   AND d."AnonimizadoEnUtc" IS NULL AND d."SustituidoEnUtc" IS NULL
                 WHERE EXISTS (SELECT 1 FROM public."ParticipacionesContratoAcceso" pa
                                WHERE pa."TenantId" = k0."TenantId" AND pa."ContratoAccesoId" = k0."Id"
                                  AND pa."TenantContratistaId" = v_tec
                                  AND NOT pa."EstaEliminado"
                                  AND pa."FechaAlta" <= v_hoy
                                  AND (pa."Estado" = 'Activa' OR (pa."Estado" = 'Retirada' AND v_hoy < pa."FechaRetirada")))
                   AND NOT k0."EstaEliminado"
                   AND k0."Estado" = 'Activo'
                   AND k0."FechaCierreReal" IS NULL
                   AND k0."FechaInicio" <= v_hoy
                   AND (k0."FechaFin" IS NULL OR v_hoy <= k0."FechaFin")
                   AND EXISTS (SELECT 1 FROM public."ProductosContratados" pc
                                WHERE pc."TenantId" = k0."TenantId" AND pc."Linea" = 'Inbound'
                                  AND pc."Estado" = 'Vigente' AND NOT pc."EstaEliminado"
                                  AND pc."VigenteDesdeUtc" <= pg_catalog.clock_timestamp())
                 ORDER BY k0."Id", d."Id";
            END;
            $function$;
            REVOKE ALL ON FUNCTION public.app_inbound_tec_documentos_para_otro() FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;
            GRANT EXECUTE ON FUNCTION public.app_inbound_tec_documentos_para_otro() TO cae_app_runtime;

            """;

        public static string Crea { get; } = (PropietarioFuncionesInbound.Comprobar + "\n" + Reescribir(SinRenuncia, SinLosDeOtro) + "\n" + ParaOtro).ReplaceLineEndings("\n");

        /// <summary>
        /// Deja la función como estaba. El Tenant TCE vuelve a recibir todos los PDF generados: volver la aplicación atrás no pide
        /// deshacer esto, porque la versión anterior no llama a la función nueva y recibe ya la lista filtrada.
        /// </summary>
        public static string Quita { get; } = (PropietarioFuncionesInbound.Comprobar + """

            DROP FUNCTION public.app_inbound_tec_documentos_para_otro();

            """ + Reescribir(SinLosDeOtro, SinRenuncia)).ReplaceLineEndings("\n");

        private static List<string> Lista(string enSql) => enSql.Split(", ").Select(fuente => fuente.Trim('\'')).ToList();

        // Reescritura por texto, como CopiaCertificadoAptitudInbound: conserva el cuerpo vigente, el propietario y los permisos.
        private static string Reescribir(string antes, string despues) => $$"""
            DO $migracion$
            DECLARE
                funcion regprocedure := 'public.app_inbound_documentos_del_contrato(uuid, uuid, uuid, uuid)'::regprocedure;
                definicion text := pg_catalog.pg_get_functiondef(funcion);
                antes text := '{{antes.Replace("'", "''", StringComparison.Ordinal)}}';
            BEGIN
                IF (length(definicion) - length(replace(definicion, antes, ''))) / length(antes) <> 1 THEN
                    RAISE EXCEPTION 'No se puede reescribir de forma inequívoca la función %: se esperaba una sola vez «%».', funcion, antes;
                END IF;
                EXECUTE replace(definicion, antes, '{{despues.Replace("'", "''", StringComparison.Ordinal)}}');
            END
            $migracion$;
            """;
    }
}
