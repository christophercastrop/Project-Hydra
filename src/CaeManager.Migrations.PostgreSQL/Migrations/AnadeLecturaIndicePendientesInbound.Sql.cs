namespace CaeManager.Migrations.PostgreSQL.Migrations;

/// <summary>
/// Lectura de Sistema con la que el Tenant TCE mantiene su índice de documentos por validar (B-21, IN-D7). La función devuelve
/// solo lo que el índice guarda: ids, nombre del tipo y fecha de subida. Ningún rol de aplicación puede ejecutarla todavía.
/// </summary>
public partial class AnadeLecturaIndicePendientesInbound
{
    // SECURITY DEFINER porque los Documentos son de otro Tenant y la RLS los oculta, como debe, a la conexión del Tenant TCE.
    // Solo Sistema en el ámbito explícito de un Tenant (sexto campo de la carga firmada, como app_inbound_recuperar_senal): una
    // sesión con usuario, sin firma o anónima recibe 42501. El Tenant TCE sale del contexto, nunca de un parámetro.
    //
    // No copia condiciones de lectura: llama a las de X-1 (app_inbound_lectura_del_contrato y
    // app_inbound_documentos_del_contrato) y encima quita todo lo de salud, también el certificado de aptitud.
    // Exige además el Centro sin baja: X-1 no lo mira, y en un Centro de baja ya no se recibe, se valida ni se reclama nada.
    //
    // Ninguna fila: hoy no hay lectura por ese contrato, su Centro está de baja o no es de este Tenant, y no queda traza.
    // Una sola fila con DocumentoId nulo: hay lectura y no hay Documentos. Quien concilia necesita distinguirlas.
    //
    // La traza se inserta en la misma sentencia que entrega las filas, sin usuario y con su propio tipo. Nace sin EXECUTE
    // para ningún rol de aplicación (decisión del 2026-12-08: sin consumidor, sin EXECUTE): el GRANT llega con su primer lector.
    public static readonly string CreaFuncion =
        """
        CREATE FUNCTION public.app_inbound_documentos_para_indice(p_contrato uuid)
            RETURNS TABLE("DocumentoId" uuid, "TrabajadorId" uuid, "TipoDocumentoNombre" text, "SubidoUtc" timestamptz)
            LANGUAGE plpgsql VOLATILE SECURITY DEFINER
            SET search_path TO 'pg_catalog', 'pg_temp'
            AS $$
        #variable_conflict use_column
        DECLARE
            v_lector uuid;
            v_hoy date;
            v_lec record;
        BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles
                            WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                RAISE EXCEPTION 'El rol % no evita la RLS: la lectura Inbound no puede comprobar los datos del Tenant propietario', current_user;
            END IF;
            SELECT x.tenant_id INTO v_lector FROM public.app_contexto_validado() x
             WHERE x.valido AND x.usuario_id IS NULL
               AND pg_catalog.split_part(pg_catalog.current_setting('app.contexto', true), '|', 6) = 'ambito';
            IF v_lector IS NULL THEN
                RAISE EXCEPTION 'Se requiere el contexto firmado de Sistema del Tenant TCE.' USING ERRCODE = '42501';
            END IF;
            IF pg_catalog.current_setting('transaction_isolation') <> 'read committed' THEN
                RAISE EXCEPTION 'La lectura para el índice solo se ejecuta en READ COMMITTED: con otra instantánea no vería una revocación ya confirmada.' USING ERRCODE = '25000';
            END IF;
            v_hoy := (pg_catalog.clock_timestamp() AT TIME ZONE 'Europe/Madrid')::date;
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
                       AND l.centro_id = v_lec.centro_id
                       AND EXISTS (SELECT 1 FROM public."Centros" z
                                    WHERE z."TenantId" = v_lector AND z."Id" = l.centro_id AND NOT z."EstaEliminado")),
                traza AS (
                    INSERT INTO public."AccesosLecturaInbound" ("Id", "TenantId", "AutorizacionId", "ConsentimientoId", "ContratoAccesoId",
                                                                "TenantLectorId", "TenantOrigenLectorId", "UsuarioId", "DocumentoId", "Tipo", "MomentoUtc")
                    SELECT public.app_inbound_nuevo_id(), v_lec.tenant_contratista, NULL::uuid, v_lec.consentimiento_id, p_contrato,
                           v_lector, NULL::uuid, NULL::uuid, NULL::uuid, 'IndicePendientes', pg_catalog.clock_timestamp()
                      FROM lec)
                SELECT o.id, o.trabajador, o.tipo, o.subido
                  FROM lec
                  LEFT JOIN (
                      SELECT d."Id" AS id, d."TrabajadorId" AS trabajador, td."Nombre"::text AS tipo, d."CreadoEnUtc" AS subido
                        FROM public."Documentos" d
                        JOIN public."TiposDocumento" td ON td."TenantId" = d."TenantId" AND td."Id" = d."TipoDocumentoId"
                       WHERE d."TenantId" = v_lec.tenant_contratista
                         AND td."Sensibilidad" <> 'CategoriaEspecialSalud' AND NOT td."SoloConclusionAptitud"
                         AND d."Id" IN (SELECT public.app_inbound_documentos_del_contrato(
                                            v_lec.tenant_contratista, v_lector, p_contrato, v_lec.centro_id))) o ON true
                 ORDER BY o.id;
        END;
        $$;
        REVOKE ALL ON FUNCTION public.app_inbound_documentos_para_indice(uuid) FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
        """.ReplaceLineEndings("\n");

    // Volver a UsuarioId obligatorio borraría o inventaría quién leyó: con alguna traza del sistema el Down se niega. Exige
    // READ COMMITTED (con otra instantánea no vería una traza confirmada antes del candado) y un rol que evite la RLS forzada.
    public static readonly string NegarDownConTrazas =
        """
        DO $aislamiento$
        BEGIN
            IF pg_catalog.current_setting('transaction_isolation') <> 'read committed' THEN
                RAISE EXCEPTION 'AnadeLecturaIndicePendientesInbound solo se revierte en READ COMMITTED.' USING ERRCODE = '25000';
            END IF;
        END
        $aislamiento$;
        LOCK TABLE public."AccesosLecturaInbound" IN SHARE ROW EXCLUSIVE MODE;
        DO $migracion$
        BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles
                            WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                RAISE EXCEPTION 'AnadeLecturaIndicePendientesInbound no se revierte: el rol % no evita la RLS y no vería las trazas de todos los Tenants.', current_user;
            END IF;
            IF EXISTS (SELECT 1 FROM public."AccesosLecturaInbound" WHERE "Tipo" IN ('IndicePendientes', 'EntregasSinDecidir')) THEN
                RAISE EXCEPTION 'AnadeLecturaIndicePendientesInbound no se revierte: hay lecturas del sistema registradas en Tenants propietarios.';
            END IF;
        END
        $migracion$;
        """.ReplaceLineEndings("\n");

    public const string QuitaFuncion = "DROP FUNCTION public.app_inbound_documentos_para_indice(uuid);";
}
