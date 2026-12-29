using System;

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>
    /// SQL de para quién es un documento cuando lo lee otro Tenant (CA-17). No es una migración: la usa la que añade las columnas
    /// <c>DestinatarioTenantTceId</c> y <c>DestinatarioCentroTceId</c> de <c>Documentos</c>, después de crearlas.
    /// <list type="bullet">
    /// <item><c>app_inbound_documentos_del_contrato</c>, por la que pasa toda lectura de un original desde otro Tenant, devuelve
    /// los generales y los específicos de ese Tenant TCE o del Centro del contrato. Su firma no cambia: la versión anterior de la
    /// aplicación recibe ya la lista filtrada durante el relevo.</item>
    /// <item><c>app_inbound_tec_documentos_para_otro</c> dice lo mismo al Tenant TEC: qué documentos suyos no recibe cada contrato. Las
    /// dos se reescriben sobre lo que instala <see cref="GeneradosConDatosDeClienteInbound"/>, que va antes y se deshace después.</item>
    /// <item>El destinatario se fija al dar de alta el documento y no cambia, y una sustitución lo conserva. Lo comprueba también
    /// la base: pasar de específico a general abriría el documento a los demás Tenants TCE.</item>
    /// </list>
    /// </summary>
    public static class DestinatarioDocumentoInbound
    {
        private const string EsParaElLector = """
            (d."DestinatarioTenantTceId" = p_lector
                              AND (d."DestinatarioCentroTceId" IS NULL OR d."DestinatarioCentroTceId" = p_centro))
            """;

        private const string DelContrato = "public.app_inbound_documentos_del_contrato(uuid, uuid, uuid, uuid)";

        private const string SinRenuncia = "AND NOT d.\"EsRenuncia\"";

        private const string SinRenunciaParaElLector = SinRenuncia + """

                 AND (d."DestinatarioTenantTceId" IS NULL AND d."DestinatarioCentroTceId" IS NULL
                      OR
            """ + " " + EsParaElLector + ")";

        private const string ParaOtro = "public.app_inbound_tec_documentos_para_otro()";

        private const string Generados = "SELECT o.id FROM para_otro o";

        // IS NOT TRUE y no NOT: lo que no se puede comparar tampoco se devuelve al leer.
        // UNION ALL: si uno sale por las dos causas se repite, y quien lo lee hace un conjunto. Con UNION, PostgreSQL recorre los
        // Documentos del Tenant en cada contrato.
        private static readonly string GeneradosYEspecificos = Generados + """

                      UNION ALL
                      SELECT d."Id" FROM public."Documentos" d
                       WHERE d."TenantId" = v_tec AND d."DestinatarioTenantTceId" IS NOT NULL
                         AND
            """ + " " + EsParaElLector
                .Replace("p_lector", "k0.\"TenantId\"", StringComparison.Ordinal)
                .Replace("p_centro", "k0.\"CentroId\"", StringComparison.Ordinal) + " IS NOT TRUE";

        // Con los permisos de quien escribe y su RLS: el sustituto es siempre de su Tenant. Si no lo ve, falla.
        // El alta también se comprueba: un documento más antiguo que el que está en uso nace ya sustituido por él.
        // AFTER: si el sustituto no existe o es de otro Tenant, contesta antes la clave foránea.
        private const string Conservacion = """
            CREATE FUNCTION public.app_documento_conserva_destinatario()
            RETURNS trigger LANGUAGE plpgsql
            SET search_path TO 'pg_catalog', 'pg_temp'
            AS $$
            BEGIN
                IF TG_OP = 'UPDATE'
                   AND (NEW."DestinatarioTenantTceId", NEW."DestinatarioCentroTceId")
                       IS DISTINCT FROM (OLD."DestinatarioTenantTceId", OLD."DestinatarioCentroTceId") THEN
                    RAISE EXCEPTION 'El destinatario de un documento no cambia.'
                        USING ERRCODE = '23514', CONSTRAINT = 'CK_Documentos_DestinatarioInmutable';
                END IF;
                IF NEW."SustituidoPorDocumentoId" IS NOT NULL AND NOT EXISTS (
                    SELECT 1 FROM public."Documentos" n
                     WHERE n."TenantId" = NEW."TenantId" AND n."Id" = NEW."SustituidoPorDocumentoId"
                       AND n."DestinatarioTenantTceId" IS NOT DISTINCT FROM NEW."DestinatarioTenantTceId"
                       AND n."DestinatarioCentroTceId" IS NOT DISTINCT FROM NEW."DestinatarioCentroTceId") THEN
                    RAISE EXCEPTION 'El sustituto debe tener el mismo destinatario.'
                        USING ERRCODE = '23514', CONSTRAINT = 'CK_Documentos_SustitutoConMismoDestinatario';
                END IF;
                RETURN NEW;
            END;
            $$;
            REVOKE ALL ON FUNCTION public.app_documento_conserva_destinatario()
                FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
            CREATE TRIGGER conserva_destinatario
                AFTER INSERT OR UPDATE OF "DestinatarioTenantTceId", "DestinatarioCentroTceId", "SustituidoPorDocumentoId"
                ON public."Documentos" FOR EACH ROW EXECUTE FUNCTION public.app_documento_conserva_destinatario();

            """;

        /// <summary>Exige las dos columnas y lo que instala <see cref="GeneradosConDatosDeClienteInbound"/>.</summary>
        public static string Crea { get; } =
            (PropietarioFuncionesInbound.Comprobar + "\n" + Conservacion
             + Reescribir(DelContrato, SinRenuncia, SinRenunciaParaElLector) + "\n"
             + Reescribir(ParaOtro, Generados, GeneradosYEspecificos)).ReplaceLineEndings("\n");

        /// <summary>
        /// Va antes de quitar las columnas. Se niega si hay algún documento específico: sin ellas pasaría a ser general.
        /// </summary>
        public static string Quita { get; } = (PropietarioFuncionesInbound.Comprobar + """

            DO $guarda$
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                    RAISE EXCEPTION 'El rol % no evita la RLS: no puede comprobar los documentos de todos los Tenants.', current_user;
                END IF;
                IF EXISTS (SELECT 1 FROM public."Documentos" WHERE "DestinatarioTenantTceId" IS NOT NULL) THEN
                    RAISE EXCEPTION 'Hay documentos con destinatario: sin la columna los leerían otros Tenants TCE.';
                END IF;
            END
            $guarda$;

            """ + Reescribir(ParaOtro, GeneradosYEspecificos, Generados) + "\n"
             + Reescribir(DelContrato, SinRenunciaParaElLector, SinRenuncia) + """

            DROP TRIGGER conserva_destinatario ON public."Documentos";
            DROP FUNCTION public.app_documento_conserva_destinatario();
            """).ReplaceLineEndings("\n");

        // Reescritura por texto, como CopiaCertificadoAptitudInbound: conserva el cuerpo vigente, el propietario y los permisos.
        private static string Reescribir(string funcion, string antes, string despues) => $$"""
            DO $migracion$
            DECLARE
                funcion regprocedure := '{{funcion}}'::regprocedure;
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
