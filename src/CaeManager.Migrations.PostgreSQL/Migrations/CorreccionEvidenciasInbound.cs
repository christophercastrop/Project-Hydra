namespace CaeManager.Migrations.PostgreSQL.Migrations;

/// <summary>
/// SQL de la corrección de una conclusión de aptitud: qué evidencia puede corregir a otra, qué ve el Tenant TEC y qué personas
/// siguen en corrección. La columna, la clave foránea, los índices y el CHECK salen del modelo.
/// </summary>
public static class CorreccionEvidenciasInbound
{
    // 04A y vuelta de 04B. También protege un rechazo sin enlace, que ya puede ocultar un «No apto»
    // a un lector anterior. El alta médica ordinaria y los cambios de otros documentos siguen disponibles.
    internal const string CrearFreno = """
        CREATE FUNCTION public.evidencia_inbound_04_cerrada() RETURNS trigger
        LANGUAGE plpgsql SECURITY INVOKER SET search_path = pg_catalog, pg_temp AS $$
        BEGIN
            IF NEW."CorrigeEvidenciaId" IS NOT NULL
               OR (NEW."SoloConclusionAptitud" AND (NEW."Estado" IS DISTINCT FROM 'Aceptada' OR NEW."ConclusionAptitud" IS NULL))
               OR (TG_OP = 'UPDATE' AND OLD."SoloConclusionAptitud"
                   AND (OLD."CorrigeEvidenciaId" IS NOT NULL OR OLD."Estado" IS DISTINCT FROM 'Aceptada')) THEN
                RAISE EXCEPTION 'La escritura de correcciones y devoluciones está cerrada.'
                    USING ERRCODE = 'check_violation', CONSTRAINT = 'TR_EvidenciasInbound_04';
            END IF;
            RETURN NEW;
        END;
        $$;
        REVOKE ALL ON FUNCTION public.evidencia_inbound_04_cerrada()
            FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
        """;

    internal const string CerrarEscritura = """
        CREATE TRIGGER "TR_EvidenciasInbound_04"
            BEFORE INSERT OR UPDATE ON public."EvidenciasInbound" FOR EACH ROW
            EXECUTE FUNCTION public.evidencia_inbound_04_cerrada();
        """;

    /// <summary>
    /// La corregida es del mismo contrato, tipo, Trabajador y Tenant TEC, es un certificado de aptitud y está Rechazada. El original
    /// puede ser otro si tiene conclusión; sin ella, solo se corrige volviendo a leer el mismo. Se ejecuta con la identidad y la RLS de quien escribe. El bloqueo compartido de la corregida y el de la fila que se
    /// actualiza ordenan una corrección y una vuelta a Aceptada simultáneas: la segunda ve lo que confirmó la primera.
    /// </summary>
    public const string CrearDisparador = """
        CREATE FUNCTION public.evidencia_inbound_correccion() RETURNS trigger
        LANGUAGE plpgsql SECURITY INVOKER SET search_path = pg_catalog, pg_temp AS $$
        BEGIN
            IF TG_OP = 'INSERT' THEN
                PERFORM 1 FROM public."EvidenciasInbound" e
                 WHERE e."TenantId" = NEW."TenantId" AND e."Id" = NEW."CorrigeEvidenciaId"
                   AND e."ContratoAccesoId" = NEW."ContratoAccesoId" AND e."TenantOrigenId" = NEW."TenantOrigenId"
                   AND e."TipoDocumentoId" = NEW."TipoDocumentoId" AND e."TrabajadorOrigenId" = NEW."TrabajadorOrigenId"
                   AND e."Estado" = 'Rechazada' AND e."SoloConclusionAptitud" AND NOT e."EstaEliminado"
                   AND (e."ConclusionAptitud" IS NOT NULL OR e."DocumentoOrigenId" = NEW."DocumentoOrigenId")
                   FOR SHARE;
                IF NOT FOUND THEN
                    RAISE EXCEPTION 'No procede corregir esa evidencia.'
                        USING ERRCODE = 'check_violation', CONSTRAINT = 'TR_EvidenciasInbound_Correccion';
                END IF;
            ELSIF EXISTS (SELECT 1 FROM public."EvidenciasInbound" e
                           WHERE e."TenantId" = NEW."TenantId" AND e."CorrigeEvidenciaId" = NEW."Id") THEN
                RAISE EXCEPTION 'Una evidencia corregida no vuelve a Aceptada.'
                    USING ERRCODE = 'check_violation', CONSTRAINT = 'TR_EvidenciasInbound_Corregida';
            END IF;
            RETURN NEW;
        END;
        $$;
        REVOKE ALL ON FUNCTION public.evidencia_inbound_correccion()
            FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
        CREATE TRIGGER "TR_EvidenciasInbound_Correccion"
            BEFORE INSERT ON public."EvidenciasInbound" FOR EACH ROW WHEN (NEW."CorrigeEvidenciaId" IS NOT NULL)
            EXECUTE FUNCTION public.evidencia_inbound_correccion();
        CREATE TRIGGER "TR_EvidenciasInbound_Corregida"
            BEFORE UPDATE OF "Estado" ON public."EvidenciasInbound" FOR EACH ROW
            WHEN (OLD."Estado" IS DISTINCT FROM 'Aceptada' AND NEW."Estado" = 'Aceptada')
            EXECUTE FUNCTION public.evidencia_inbound_correccion();
        """;

    public const string QuitarDisparador = """
        DROP TRIGGER "TR_EvidenciasInbound_Corregida" ON public."EvidenciasInbound";
        DROP TRIGGER "TR_EvidenciasInbound_Correccion" ON public."EvidenciasInbound";
        DROP FUNCTION public.evidencia_inbound_correccion();
        """;

    private const string ConclusionTambienRechazadaNoSale =
        """
        NOT (e."SoloConclusionAptitud" AND (e."Estado" = 'Aceptada' OR e."ConclusionAptitud" IS NOT NULL
            OR EXISTS (SELECT 1 FROM public."EvidenciasInbound" x WHERE x."TenantId" = e."TenantId" AND x."CorrigeEvidenciaId" = e."Id")))
        """;

    /// <summary>
    /// Las tres versiones de la función callan también una conclusión Rechazada: el Tenant TEC ve las mismas filas antes y después
    /// de corregirla. Sigue viendo un certificado Rechazado sin conclusión hasta que alguien lo lee: entonces ya no se le devuelve.
    /// </summary>
    public static string OcultarConclusionRechazada =>
        EnCadaVersion(LecturaVeredictosTecPorAsignacion.AptitudAceptadaNoSale, ConclusionTambienRechazadaNoSale);

    public static string MostrarConclusionRechazada =>
        EnCadaVersion(ConclusionTambienRechazadaNoSale, LecturaVeredictosTecPorAsignacion.AptitudAceptadaNoSale);

    /// <summary>
    /// Los «No apto» Rechazados que siguen bloqueando porque la última evidencia de su cadena de correcciones no está Aceptada. Una
    /// versión de la aplicación anterior a esta migración no los tendría en cuenta: tiene que dar cero antes de volver a ella.
    /// Solo para la vuelta al corte 3, con un rol que evite la RLS y sin cola de revisión de identidad.
    /// El turno 09 impide bajar con solicitudes pendientes. Sin ellas rige la regla de <c>EvidenciaValorable.LeerAsync</c>, que además
    /// bloquea ante un ciclo; aquí no hace falta, porque la base lo impide.
    /// </summary>
    public const string EnCorreccion = """
        WITH RECURSIVE cadena AS (
            SELECT n."TenantId" AS tenant, n."Id" AS no_apto, n."Id" AS ultima, n."Estado" AS estado, ARRAY[n."Id"] AS camino
              FROM public."EvidenciasInbound" n
             WHERE n."SoloConclusionAptitud" AND n."ConclusionAptitud" = 'NoApto' AND n."Estado" <> 'Aceptada' AND NOT n."EstaEliminado"
            UNION ALL
            SELECT c.tenant, c.no_apto, s."Id", s."Estado", c.camino || s."Id"
              FROM cadena c JOIN public."EvidenciasInbound" s ON s."TenantId" = c.tenant AND s."CorrigeEvidenciaId" = c.ultima
             WHERE NOT s."EstaEliminado" AND NOT s."Id" = ANY(c.camino)
        )
        SELECT c.tenant AS "TenantId", c.no_apto AS "EvidenciaId" FROM cadena c
         WHERE c.estado <> 'Aceptada'
           AND NOT EXISTS (SELECT 1 FROM public."EvidenciasInbound" s
                            WHERE s."TenantId" = c.tenant AND s."CorrigeEvidenciaId" = c.ultima AND NOT s."EstaEliminado"
                              AND NOT s."Id" = ANY(c.camino))
        """;

    // Reescritura por texto, como CopiaCertificadoAptitudInbound: cada función ya desplegada contiene el filtro una sola vez.
    private static string EnCadaVersion(string antes, string despues) => $$"""
        DO $migracion$
        DECLARE
            funcion regprocedure;
            definicion text;
            antes text := '{{antes.Replace("'", "''", StringComparison.Ordinal)}}';
        BEGIN
            FOREACH funcion IN ARRAY ARRAY['public.app_inbound_tec_veredictos()'::regprocedure,
                    'public.app_inbound_tec_veredictos_v2()'::regprocedure, 'public.app_inbound_tec_veredictos_v3()'::regprocedure] LOOP
                definicion := pg_catalog.pg_get_functiondef(funcion);
                IF (length(definicion) - length(replace(definicion, antes, ''))) / length(antes) <> 1 THEN
                    RAISE EXCEPTION 'No se puede reescribir de forma inequívoca la función %.', funcion;
                END IF;
                EXECUTE replace(definicion, antes, '{{despues.Replace("'", "''", StringComparison.Ordinal)}}');
            END LOOP;
        END
        $migracion$;
        """.ReplaceLineEndings("\n");
}
