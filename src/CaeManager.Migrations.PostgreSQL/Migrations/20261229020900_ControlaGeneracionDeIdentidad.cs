using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations;

public partial class ControlaGeneracionDeIdentidad : Migration
{
    private static readonly string FrenoAnterior = CorreccionEvidenciasInbound.CrearFreno
        .Replace("CREATE FUNCTION", "CREATE OR REPLACE FUNCTION", StringComparison.Ordinal);

    // Solo se coteja un carné distinto del que abrió la estancia. Con el original se puede
    // salir siempre. La generación se lee después del posible FOR SHARE sobre el Trabajador.
    private const string SalidaAnterior = "RETURN COALESCE(coincide, false);";
    private static readonly string SalidaConGeneracion = """
        RETURN COALESCE(coincide, false) AND EXISTS (
            SELECT FROM public."CredencialesAcceso" cr
             WHERE cr."TenantId" = public.app_ctx_tenant_id()
               AND cr."Id" = p_credencial AND cr."Serie" = p_serie
               AND cr."Estado" = 'Emitida' AND NOT cr."EstaEliminado"
               AND COALESCE((SELECT g."Generacion" FROM public."GeneracionesIdentidad" g
                    WHERE g."TenantId" = cr."TenantOrigenId" AND g."TrabajadorId" = cr."TrabajadorOrigenId"), 0)
                 = COALESCE((SELECT s."Generacion" FROM public."GeneracionesCarne" s
                    WHERE s."TenantId" = cr."TenantId" AND s."CredencialId" = cr."Id" AND s."Serie" = cr."Serie"), 0));
        """.ReplaceLineEndings("\n");

    private static string AjustarCotejoSalida(string origen, string destino) => $$"""
        DO $salida$
        DECLARE
            cuerpo text;
            anterior text := $antes${{origen}}$antes$;
            siguiente text := $despues${{destino}}$despues$;
        BEGIN
            SELECT pg_catalog.pg_get_functiondef(p.oid) INTO STRICT cuerpo
              FROM pg_catalog.pg_proc p
             WHERE p.oid = 'public.app_inbound_tce_coteja_salida(uuid,uuid,integer,boolean)'::regprocedure
               AND pg_catalog.pg_get_userbyid(p.proowner) = current_user AND p.prosecdef;
            IF length(cuerpo) - length(replace(cuerpo, anterior, '')) <> length(anterior) THEN
                RAISE EXCEPTION 'Definición inesperada en el cotejo de salida con otro carné';
            END IF;
            EXECUTE replace(cuerpo, anterior, siguiente);
        END $salida$;
        """;

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(PropietarioFuncionesInbound.Comprobar);
        // Al cerrar de nuevo 04 puede haber correcciones aceptadas. Ambos disparadores de
        // identidad cambian su testigo. El cierre sigue prohibiendo cualquier edición directa.
        var frenoConGeneracion = FrenoAnterior.Replace("""
            AS $$
            BEGIN
            """, """
            AS $$
            DECLARE
                esperada public."EvidenciasInbound"%ROWTYPE;
            BEGIN
                IF TG_OP = 'UPDATE' AND pg_catalog.pg_trigger_depth() > 1
                   AND OLD."CorrigeEvidenciaId" IS NOT NULL AND OLD."SoloConclusionAptitud"
                   AND OLD."Estado" = 'Aceptada' AND OLD."Version" IS DISTINCT FROM NEW."Version" THEN
                    esperada := OLD;
                    esperada."Version" := NEW."Version";
                    IF NEW IS NOT DISTINCT FROM esperada AND EXISTS (
                        SELECT FROM pg_catalog.pg_proc p
                         WHERE p.oid = 'public.registra_generacion_identidad()'::regprocedure
                           AND pg_catalog.pg_get_userbyid(p.proowner) = current_user
                    ) THEN RETURN NEW; END IF;
                END IF;
            """, StringComparison.Ordinal);
        if (frenoConGeneracion == FrenoAnterior)
            throw new InvalidOperationException("Definición inesperada del cierre de correcciones de Evidencias Inbound.");
        migrationBuilder.Sql(frenoConGeneracion);
        migrationBuilder.Sql("""
            ALTER TABLE public."ConfiguracionesInboundTenant" ADD COLUMN "RevalidacionIdentidad" uuid[] NOT NULL DEFAULT '{}'::uuid[];
            GRANT UPDATE ("RevalidacionIdentidad") ON TABLE public."ConfiguracionesInboundTenant" TO cae_app_runtime;
            ALTER TABLE public."CambiosConfiguracionInbound" ADD COLUMN "ClienteEmpresarialId" uuid,
                ADD CONSTRAINT "FK_CambiosConfiguracionInbound_ClienteEmpresarial"
                FOREIGN KEY ("TenantId","ClienteEmpresarialId") REFERENCES public."Empresas" ("TenantId","Id");
            ALTER TABLE public."CambiosConfiguracionInbound" DROP CONSTRAINT "CK_CambiosConfiguracionInbound_Ajuste", ADD CONSTRAINT "CK_CambiosConfiguracionInbound_Ajuste" CHECK ("Ajuste" IN ('C-1', 'C-2', 'C-3', 'C-4', 'C-5', 'C-6', 'C-7', 'C-8', 'C-9', 'C-10', 'AltaPorCif', 'AltaSubcontratacion', 'PlazoRegistrosAccesoDias', 'RevalidacionIdentidad'));
            ALTER TABLE public."CambiosConfiguracionInbound" DROP CONSTRAINT "CK_CambiosConfiguracionInbound_ValoresDelAjuste", ADD CONSTRAINT "CK_CambiosConfiguracionInbound_ValoresDelAjuste" CHECK (CASE WHEN "Ajuste" = 'AltaPorCif' THEN "ValorAnterior" IN ('ConAceptacion', 'Automatica') AND "ValorNuevo" IN ('ConAceptacion', 'Automatica') WHEN "Ajuste" = 'AltaSubcontratacion' THEN "ValorAnterior" IN ('RequiereConfirmacion', 'Directa') AND "ValorNuevo" IN ('RequiereConfirmacion', 'Directa') WHEN "Ajuste" = 'PlazoRegistrosAccesoDias' THEN (CASE WHEN "ValorAnterior" ~ '^[1-9][0-9]{0,9}$' THEN "ValorAnterior"::bigint <= 2147483647 ELSE "ValorAnterior" = 'SinConfigurar' END) AND (CASE WHEN "ValorNuevo" ~ '^[1-9][0-9]{0,9}$' THEN "ValorNuevo"::bigint <= 2147483647 ELSE "ValorNuevo" = 'SinConfigurar' END) WHEN "Ajuste" = 'RevalidacionIdentidad' THEN "ValorAnterior" IN ('Apagada','Activa') AND "ValorNuevo" IN ('Apagada','Activa') ELSE "ValorAnterior" IN ('Apagada', 'SoloProponer', 'Activa') AND "ValorNuevo" IN ('Apagada', 'SoloProponer', 'Activa') END);
            ALTER TABLE public."CambiosConfiguracionInbound" ADD CONSTRAINT "CK_CambiosConfiguracionInbound_ClienteEmpresarial" CHECK (("Ajuste" = 'RevalidacionIdentidad') = ("ClienteEmpresarialId" IS NOT NULL) AND "ClienteEmpresarialId" IS DISTINCT FROM '00000000-0000-0000-0000-000000000000'::uuid);
            CREATE FUNCTION public.valida_clientes_revalidacion() RETURNS trigger
            LANGUAGE plpgsql SECURITY INVOKER SET search_path = pg_catalog, pg_temp AS $$
            BEGIN
                IF cardinality(NEW."RevalidacionIdentidad") <> (
                    SELECT count(*) FROM public."Empresas" e
                     WHERE e."TenantId"=NEW."TenantId" AND e."Id"=ANY(NEW."RevalidacionIdentidad")) THEN
                    RAISE EXCEPTION 'El conjunto debe contener Empresas distintas del Tenant propietario' USING ERRCODE='23514';
                END IF;
                RETURN NEW;
            END $$;
            REVOKE ALL ON FUNCTION public.valida_clientes_revalidacion() FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
            CREATE TRIGGER "TR_ClientesRevalidacion" BEFORE INSERT OR UPDATE OF "RevalidacionIdentidad"
                ON public."ConfiguracionesInboundTenant" FOR EACH ROW EXECUTE FUNCTION public.valida_clientes_revalidacion();

            -- Estado interno de los disparadores. No se conserva el documento de identidad.
            CREATE TABLE public."GeneracionesIdentidad" (
                "TenantId" uuid NOT NULL, "TrabajadorId" uuid NOT NULL, "Generacion" bigint NOT NULL,
                PRIMARY KEY ("TenantId","TrabajadorId"));
            CREATE TABLE public."GeneracionesCarne" (
                "TenantId" uuid NOT NULL, "CredencialId" uuid NOT NULL, "Serie" integer NOT NULL, "Generacion" bigint NOT NULL,
                PRIMARY KEY ("TenantId","CredencialId","Serie"));
            CREATE TABLE public."CortesRevisionIdentidad" (
                "TenantId" uuid NOT NULL, "ClienteEmpresarialId" uuid NOT NULL, "TenantOrigenId" uuid NOT NULL,
                "TrabajadorOrigenId" uuid NOT NULL, "Generacion" bigint NOT NULL, "CorteUtc" timestamptz NOT NULL,
                PRIMARY KEY ("TenantId","ClienteEmpresarialId","TenantOrigenId","TrabajadorOrigenId"));
            ALTER TABLE public."CortesRevisionIdentidad" ENABLE ROW LEVEL SECURITY;
            ALTER TABLE public."CortesRevisionIdentidad" FORCE ROW LEVEL SECURITY;
            REVOKE ALL ON TABLE public."CortesRevisionIdentidad" FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
            CREATE TABLE public."ColaRevisionIdentidad" (
                "TenantId" uuid NOT NULL, "ClienteEmpresarialId" uuid NOT NULL, "TenantOrigenId" uuid NOT NULL,
                "TrabajadorOrigenId" uuid NOT NULL, "EvidenciaId" uuid NOT NULL, "Generacion" bigint NOT NULL,
                "VersionEvidencia" uuid NOT NULL, "CorteUtc" timestamptz NOT NULL DEFAULT clock_timestamp(),
                "TestigoDiferido" uuid,
                PRIMARY KEY ("TenantId","EvidenciaId","Generacion"));
            ALTER TABLE public."GeneracionesIdentidad" ENABLE ROW LEVEL SECURITY;
            ALTER TABLE public."GeneracionesIdentidad" FORCE ROW LEVEL SECURITY;
            REVOKE ALL ON TABLE public."GeneracionesIdentidad" FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
            ALTER TABLE public."GeneracionesCarne" ENABLE ROW LEVEL SECURITY;
            ALTER TABLE public."GeneracionesCarne" FORCE ROW LEVEL SECURITY;
            REVOKE ALL ON TABLE public."GeneracionesCarne" FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
            ALTER TABLE public."ColaRevisionIdentidad" ENABLE ROW LEVEL SECURITY;
            ALTER TABLE public."ColaRevisionIdentidad" FORCE ROW LEVEL SECURITY;
            REVOKE ALL ON TABLE public."ColaRevisionIdentidad" FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
            -- La copia sigue siendo legible durante una interrupción. Ni su versión ni la
            -- cola deben delatar entonces que cambió la identidad en el Tenant de origen.
            -- Solo se entrega el testigo opaco del último corte al recuperar la lectura.
            CREATE FUNCTION public.testigo_revision_diferida(p_evidencia uuid) RETURNS uuid
            LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $$
                SELECT q."TestigoDiferido"
                  FROM public."ColaRevisionIdentidad" q
                  JOIN public."CortesRevisionIdentidad" k USING
                       ("TenantId","ClienteEmpresarialId","TenantOrigenId","TrabajadorOrigenId","Generacion")
                  JOIN public."EvidenciasInbound" e ON e."TenantId"=q."TenantId" AND e."Id"=q."EvidenciaId"
                   AND e."TenantOrigenId"=q."TenantOrigenId" AND e."TrabajadorOrigenId"=q."TrabajadorOrigenId"
                  JOIN LATERAL public.app_inbound_lectura_del_contrato(q."TenantId",e."ContratoAccesoId",
                       (clock_timestamp() AT TIME ZONE 'Europe/Madrid')::date) l ON l.tenant_contratista=q."TenantOrigenId"
                 WHERE q."TenantId"=public.app_ctx_tenant_id() AND public.app_ctx_valido()
                   AND q."EvidenciaId"=p_evidencia AND q."TestigoDiferido" IS NOT NULL
                   AND q."TrabajadorOrigenId" IN (SELECT x FROM public.app_inbound_trabajadores_del_contrato(
                       q."TenantOrigenId",q."TenantId",e."ContratoAccesoId",l.centro_id) x)
            $$;
            REVOKE ALL ON FUNCTION public.testigo_revision_diferida(uuid)
                FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
            GRANT EXECUTE ON FUNCTION public.testigo_revision_diferida(uuid) TO cae_app_runtime;
            CREATE POLICY aislamiento_tenant ON public."ColaRevisionIdentidad" FOR SELECT TO cae_app_runtime
                USING ("TenantId" = (SELECT public.app_ctx_tenant_id()) AND
                    ("TestigoDiferido" IS NULL OR "TestigoDiferido"=public.testigo_revision_diferida("EvidenciaId")));
            GRANT SELECT ("TenantId","EvidenciaId") ON TABLE public."ColaRevisionIdentidad" TO cae_app_runtime;
            -- El cotejo previo al veredicto o al registro en firme comparte la lectura
            -- de fija_generacion_veredicto, incluso fuera del periodo laboral.
            CREATE FUNCTION public.app_inbound_bloquear_trabajador_del_documento(
                p_tec uuid, p_contrato uuid, p_documento uuid, p_trabajador uuid) RETURNS boolean
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $$
            DECLARE
                lector uuid;
                hoy date := (clock_timestamp() AT TIME ZONE 'Europe/Madrid')::date;
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles
                                WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                    RAISE EXCEPTION 'El rol % no evita la RLS: la lectura Inbound no puede comprobar los datos del Tenant propietario', current_user;
                END IF;
                lector := public.app_ctx_tenant_id();
                IF public.app_ctx_valido() IS NOT TRUE OR lector IS NULL OR public.app_ctx_usuario_id() IS NULL THEN
                    RAISE EXCEPTION 'El bloqueo del Trabajador exige un contexto firmado con Tenant y usuario.' USING ERRCODE='42501';
                END IF;
                IF current_setting('transaction_isolation') <> 'read committed' THEN
                    RAISE EXCEPTION 'El cotejo de identidad exige READ COMMITTED.' USING ERRCODE='25000';
                END IF;

                PERFORM 1
                  FROM public.app_inbound_lectura_del_contrato(lector,p_contrato,hoy) l
                  JOIN public."Documentos" d ON d."TenantId"=l.tenant_contratista AND d."Id"=p_documento
                  JOIN public."Trabajadores" t ON t."TenantId"=d."TenantId" AND t."Id"=d."TrabajadorId"
                 WHERE l.tenant_contratista=p_tec AND t."Id"=p_trabajador
                   AND d."Id" IN (SELECT public.app_inbound_documentos_del_contrato(
                       l.tenant_contratista,lector,p_contrato,l.centro_id))
                   FOR SHARE OF t;
                RETURN FOUND;
            END $$;
            REVOKE ALL ON FUNCTION public.app_inbound_bloquear_trabajador_del_documento(uuid,uuid,uuid,uuid)
                FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
            GRANT EXECUTE ON FUNCTION public.app_inbound_bloquear_trabajador_del_documento(uuid,uuid,uuid,uuid) TO cae_app_runtime;

            -- La generación vista es la del último corte del Cliente empresarial.
            -- Antes de esta migración no había cortes. Cero representa ese mismo estado.
            ALTER TABLE public."VeredictosInbound" ADD COLUMN "GeneracionIdentidadVista" bigint NOT NULL DEFAULT 0;
            CREATE FUNCTION public.fija_generacion_veredicto() RETURNS trigger
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $$
            DECLARE
                trabajador uuid;
                actual bigint;
                hoy date := (clock_timestamp() AT TIME ZONE 'Europe/Madrid')::date;
            BEGIN
                IF TG_OP='INSERT' THEN
                    NEW."GeneracionIdentidadVista" := 0;
                ELSIF NEW."GeneracionIdentidadVista" IS DISTINCT FROM OLD."GeneracionIdentidadVista" THEN
                    RAISE EXCEPTION 'La generación vista es inmutable' USING ERRCODE='23514';
                ELSIF NEW."Estado" <> 'Materializado' OR OLD."Estado" <> 'EnVentana' THEN
                    RETURN NEW;
                END IF;
                IF NEW."Tipo" <> 'Validado' THEN RETURN NEW; END IF;

                -- No consultar la identidad por un identificador aportado sin lectura.
                -- Serializar con el cambio del número hasta confirmar la evidencia.
                SELECT t."Id" INTO trabajador
                  FROM public.app_inbound_lectura_del_contrato(NEW."TenantId",NEW."ContratoAccesoId",hoy) l
                  JOIN public."Documentos" d ON d."TenantId"=l.tenant_contratista AND d."Id"=NEW."DocumentoOrigenId"
                  JOIN public."Trabajadores" t ON t."TenantId"=d."TenantId" AND t."Id"=d."TrabajadorId"
                 WHERE NEW."TenantId"=public.app_ctx_tenant_id() AND public.app_ctx_valido()
                   AND public.app_ctx_usuario_id() IS NOT NULL AND l.tenant_contratista=NEW."TenantOrigenId"
                   AND d."Id" IN (SELECT public.app_inbound_documentos_del_contrato(
                       l.tenant_contratista,NEW."TenantId",NEW."ContratoAccesoId",l.centro_id))
                   FOR SHARE OF t;
                -- Si se retiró la lectura durante la copia, no aplicar ni descartar.
                -- Un Documento de Empresa carece de Trabajador.
                IF TG_OP='UPDATE' AND EXISTS (
                    SELECT FROM public."EvidenciasInbound" e
                     WHERE e."TenantId"=NEW."TenantId" AND e."Id"=NEW."EvidenciaId"
                       AND e."TrabajadorOrigenId" IS DISTINCT FROM trabajador) THEN
                    RAISE EXCEPTION 'No se pudo confirmar el Trabajador del Documento original'
                        USING ERRCODE='23514', CONSTRAINT='TR_VeredictosInbound_LecturaInterrumpida';
                END IF;
                IF trabajador IS NULL THEN RETURN NEW; END IF;

                -- Otra sentencia para ver el corte confirmado durante la espera.
                SELECT k."Generacion" INTO actual
                  FROM public."ContratosAcceso" c JOIN public."CortesRevisionIdentidad" k
                    ON k."TenantId"=c."TenantId" AND k."ClienteEmpresarialId"=c."ClienteEmpresarialId"
                 WHERE c."TenantId"=NEW."TenantId" AND c."Id"=NEW."ContratoAccesoId"
                   AND k."TenantOrigenId"=NEW."TenantOrigenId" AND k."TrabajadorOrigenId"=trabajador;
                IF TG_OP='INSERT' THEN
                    NEW."GeneracionIdentidadVista" := COALESCE(actual,0);
                ELSIF OLD."GeneracionIdentidadVista" <> COALESCE(actual,0) THEN
                    RAISE EXCEPTION 'El número cambió tras la validación'
                        USING ERRCODE='23514', CONSTRAINT='TR_VeredictosInbound_IdentidadCambiada';
                END IF;
                RETURN NEW;
            END $$;
            REVOKE ALL ON FUNCTION public.fija_generacion_veredicto()
                FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
            CREATE TRIGGER "TR_VeredictosInbound_VerificaGeneracion" BEFORE INSERT OR UPDATE ON public."VeredictosInbound"
                FOR EACH ROW EXECUTE FUNCTION public.fija_generacion_veredicto();

            CREATE FUNCTION public.registra_generacion_identidad() RETURNS trigger
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $$
            DECLARE
                actual bigint;
                hoy date := (clock_timestamp() AT TIME ZONE 'Europe/Madrid')::date;
            BEGIN
                -- La baja lógica es reversible. Solo la anonimización suprime la identidad.
                IF NEW."AnonimizadoEnUtc" IS NOT NULL OR
                    (pg_catalog.regexp_replace(
                NULLIF(pg_catalog.upper(pg_catalog.translate(OLD."Dni",
                    E'.- \t\n\u000B\f\r\u0085\u00A0\u1680\u2000\u2001\u2002\u2003\u2004\u2005\u2006\u2007\u2008\u2009\u200A\u2028\u2029\u202F\u205F\u3000',
                    '') COLLATE "C"), ''),
                '^([0-9]{7}[A-Z])$', E'0\\1')) IS NOT DISTINCT FROM (pg_catalog.regexp_replace(
                NULLIF(pg_catalog.upper(pg_catalog.translate(NEW."Dni",
                    E'.- \t\n\u000B\f\r\u0085\u00A0\u1680\u2000\u2001\u2002\u2003\u2004\u2005\u2006\u2007\u2008\u2009\u200A\u2028\u2029\u202F\u205F\u3000',
                    '') COLLATE "C"), ''),
                '^([0-9]{7}[A-Z])$', E'0\\1')) THEN
                    RETURN NEW;
                END IF;
                INSERT INTO public."GeneracionesIdentidad" AS g VALUES (NEW."TenantId",NEW."Id",1)
                ON CONFLICT ("TenantId","TrabajadorId") DO UPDATE SET "Generacion"=g."Generacion"+1
                RETURNING "Generacion" INTO actual;

                -- Aunque falte lectura, conservar el corte si queda una aceptación
                -- o una validación pendiente. El corte no se publica durante la interrupción.
                -- Conservar también los contratos legibles sin evidencia para invalidar el cumplimiento.
                WITH afectados AS MATERIALIZED (
                    SELECT c."TenantId", c."ClienteEmpresarialId", c."Id",
                           l.tenant_contratista IS NOT NULL AS legible,
                           c."ClienteEmpresarialId"=ANY(cfg."RevalidacionIdentidad") AS activa
                      FROM public."ContratosAcceso" c
                      JOIN public."ConfiguracionesInboundTenant" cfg ON cfg."TenantId"=c."TenantId" AND NOT cfg."EstaEliminado"
                       AND (c."ClienteEmpresarialId"=ANY(cfg."RevalidacionIdentidad")
                            OR EXISTS (SELECT FROM public."ColaRevisionIdentidad" q
                                WHERE q."TenantId"=c."TenantId" AND q."ClienteEmpresarialId"=c."ClienteEmpresarialId"
                                  AND q."TenantOrigenId"=NEW."TenantId" AND q."TrabajadorOrigenId"=NEW."Id"))
                      LEFT JOIN LATERAL public.app_inbound_lectura_del_contrato(c."TenantId",c."Id",hoy) l
                        ON l.tenant_contratista=NEW."TenantId"
                       AND NEW."Id" IN (SELECT x FROM public.app_inbound_trabajadores_del_contrato(
                           NEW."TenantId",c."TenantId",c."Id",l.centro_id) x)
                     WHERE l.tenant_contratista IS NOT NULL OR EXISTS (
                         SELECT FROM public."EvidenciasInbound" e
                          WHERE e."TenantId"=c."TenantId" AND e."ContratoAccesoId"=c."Id"
                            AND e."TenantOrigenId"=NEW."TenantId" AND e."TrabajadorOrigenId"=NEW."Id"
                            AND e."Estado"='Aceptada' AND NOT e."EstaEliminado")
                        OR EXISTS (
                            SELECT FROM public."VeredictosInbound" v
                            JOIN public."Documentos" d ON d."TenantId"=v."TenantOrigenId" AND d."Id"=v."DocumentoOrigenId"
                             WHERE v."TenantId"=c."TenantId" AND v."ContratoAccesoId"=c."Id"
                               AND v."TenantOrigenId"=NEW."TenantId" AND d."TrabajadorId"=NEW."Id"
                               AND v."Tipo"='Validado' AND v."Estado"='EnVentana')
                ), cortes AS (
                    INSERT INTO public."CortesRevisionIdentidad"
                    SELECT DISTINCT c."TenantId",c."ClienteEmpresarialId",NEW."TenantId",NEW."Id",actual,statement_timestamp()
                      FROM afectados c
                    ON CONFLICT ("TenantId","ClienteEmpresarialId","TenantOrigenId","TrabajadorOrigenId")
                    DO UPDATE SET "Generacion"=EXCLUDED."Generacion", "CorteUtc"=EXCLUDED."CorteUtc"
                ), renovadas AS (
                    -- El testigo de la decisión cambia incluso al recuperar el número anterior.
                    -- El UPDATE y la resolución del veredicto se serializan sobre la misma evidencia.
                    UPDATE public."EvidenciasInbound" e SET "Version"=public.app_inbound_nuevo_id()
                      FROM afectados c
                     WHERE c.legible AND c."TenantId"=e."TenantId" AND c."Id"=e."ContratoAccesoId"
                       AND e."TenantOrigenId"=NEW."TenantId" AND e."TrabajadorOrigenId"=NEW."Id"
                       AND e."Estado"='Aceptada' AND NOT e."EstaEliminado"
                       AND (c.activa OR EXISTS (SELECT FROM public."ColaRevisionIdentidad" q
                            WHERE q."TenantId"=e."TenantId" AND q."EvidenciaId"=e."Id"))
                    RETURNING e."TenantId",c."ClienteEmpresarialId",e."Id",e."Version"
                ), diferidas AS (
                    SELECT e."TenantId",c."ClienteEmpresarialId",e."Id",e."Version"
                      FROM afectados c JOIN public."EvidenciasInbound" e
                        ON c."TenantId"=e."TenantId" AND c."Id"=e."ContratoAccesoId"
                     WHERE NOT c.legible AND e."TenantOrigenId"=NEW."TenantId" AND e."TrabajadorOrigenId"=NEW."Id"
                       AND e."Estado"='Aceptada' AND NOT e."EstaEliminado"
                       AND (c.activa OR EXISTS (SELECT FROM public."ColaRevisionIdentidad" q
                            WHERE q."TenantId"=e."TenantId" AND q."EvidenciaId"=e."Id"))
                     FOR UPDATE OF e
                ), solicitudes AS (
                    INSERT INTO public."ColaRevisionIdentidad"
                        ("TenantId","ClienteEmpresarialId","TenantOrigenId","TrabajadorOrigenId","EvidenciaId","Generacion","VersionEvidencia","TestigoDiferido")
                    SELECT r."TenantId",r."ClienteEmpresarialId",NEW."TenantId",NEW."Id",r."Id",actual,r."Version",NULL::uuid
                      FROM renovadas r
                    UNION ALL
                    SELECT d."TenantId",d."ClienteEmpresarialId",NEW."TenantId",NEW."Id",d."Id",actual,d."Version",public.app_inbound_nuevo_id()
                      FROM diferidas d
                ), interrumpidos AS (
                    -- No se levanta el bloqueo de salud ni se genera historial de salud.
                    UPDATE public."EstadosCumplimientoInbound" ec
                       SET "Estado"=NULL, "Causa"=NULL, "Vencimiento"=NULL, "Revision"=ec."Revision"+1
                      FROM afectados c
                     WHERE c.legible AND c.activa AND ec."TenantId"=c."TenantId" AND ec."ContratoAccesoId"=c."Id"
                       AND ec."TrabajadorOrigenId"=NEW."Id" AND ec."Estado" IS NOT NULL AND NOT ec."SoloEstadoActual"
                    RETURNING ec."TenantId",ec."Id",ec."Revision"
                )
                INSERT INTO public."CambiosCumplimientoInbound"
                    ("Id","TenantId","EstadoCumplimientoId","Revision","FechaEfecto","FechadoAlProcesar")
                SELECT public.app_inbound_nuevo_id(),"TenantId","Id","Revision",hoy,true FROM interrumpidos;
                RETURN NEW;
            END $$;
            CREATE FUNCTION public.sella_generacion_carne() RETURNS trigger
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $$
            BEGIN
                IF TG_OP='UPDATE' AND NEW."Serie"=OLD."Serie" THEN RETURN NEW; END IF;
                PERFORM 1 FROM public."Trabajadores" t WHERE t."TenantId"=NEW."TenantOrigenId" AND t."Id"=NEW."TrabajadorOrigenId" FOR SHARE;
                INSERT INTO public."GeneracionesCarne"
                    SELECT NEW."TenantId",NEW."Id",NEW."Serie",g."Generacion"
                      FROM public."GeneracionesIdentidad" g
                     WHERE g."TenantId"=NEW."TenantOrigenId" AND g."TrabajadorId"=NEW."TrabajadorOrigenId";
                RETURN NEW;
            END $$;
            REVOKE ALL ON FUNCTION public.registra_generacion_identidad(), public.sella_generacion_carne()
                FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
            -- El rol de ejecución sigue sin permiso para modificar la cola ni consultar la generación.
            -- Solo el cambio de veredicto de la evidencia exacta consume sus solicitudes, en la misma transacción.
            CREATE FUNCTION public.resuelve_revision_identidad() RETURNS trigger
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $$
            DECLARE
                solicitud public."ColaRevisionIdentidad"%ROWTYPE;
                actor uuid;
            BEGIN
                SELECT q.* INTO solicitud FROM public."ColaRevisionIdentidad" q
                 WHERE q."TenantId"=OLD."TenantId" AND q."EvidenciaId"=OLD."Id"
                 ORDER BY q."Generacion" DESC LIMIT 1 FOR UPDATE;
                IF NOT FOUND OR OLD."SoloConclusionAptitud" THEN RETURN NEW; END IF;
                actor := public.app_ctx_usuario_id();
                IF NOT COALESCE(public.app_ctx_valido(),false) OR actor IS NULL
                    OR public.app_ctx_tenant_id() IS DISTINCT FROM OLD."TenantId"
                    OR NEW."TenantId" IS DISTINCT FROM OLD."TenantId" OR NEW."Id" IS DISTINCT FROM OLD."Id"
                    OR NEW."ContratoAccesoId" IS DISTINCT FROM OLD."ContratoAccesoId"
                    OR NEW."TenantOrigenId" IS DISTINCT FROM solicitud."TenantOrigenId"
                    OR NEW."TrabajadorOrigenId" IS DISTINCT FROM solicitud."TrabajadorOrigenId"
                    OR OLD."Estado"<>'Aceptada'
                    OR NOT ((NEW."Estado"='Aceptada' AND NEW."ValidadaPorUsuarioId" IS NOT DISTINCT FROM actor
                             AND NEW."ValidadaEnUtc">OLD."ValidadaEnUtc")
                         OR (NEW."Estado"='Rechazada' AND NEW."RechazadaPorUsuarioId" IS NOT DISTINCT FROM actor)) THEN
                    RAISE EXCEPTION 'No se puede resolver la revisión de identidad' USING ERRCODE='42501';
                END IF;
                IF OLD."Version" IS DISTINCT FROM solicitud."VersionEvidencia" OR NEW."Version"=OLD."Version"
                    OR (solicitud."TestigoDiferido" IS NOT NULL AND NEW."Estado"='Aceptada'
                        AND solicitud."TestigoDiferido" IS DISTINCT FROM public.testigo_revision_diferida(OLD."Id"))
                    OR NOT EXISTS (
                        SELECT FROM public."CortesRevisionIdentidad" c
                        JOIN public."ContratosAcceso" a ON a."TenantId"=c."TenantId"
                            AND a."ClienteEmpresarialId"=c."ClienteEmpresarialId"
                         WHERE a."Id"=OLD."ContratoAccesoId" AND c."TenantId"=solicitud."TenantId"
                           AND c."ClienteEmpresarialId"=solicitud."ClienteEmpresarialId"
                           AND c."TenantOrigenId"=solicitud."TenantOrigenId"
                           AND c."TrabajadorOrigenId"=solicitud."TrabajadorOrigenId"
                           AND c."Generacion"=solicitud."Generacion") THEN
                    RAISE EXCEPTION 'La revisión de identidad ha cambiado' USING ERRCODE='40001';
                END IF;
                DELETE FROM public."ColaRevisionIdentidad" q
                 WHERE q."TenantId"=solicitud."TenantId" AND q."EvidenciaId"=solicitud."EvidenciaId"
                   AND q."Generacion"<=solicitud."Generacion";
                RETURN NEW;
            END $$;
            REVOKE ALL ON FUNCTION public.resuelve_revision_identidad() FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
            CREATE TRIGGER "TR_ResolucionIdentidad" AFTER UPDATE OF "Estado","ValidadaEnUtc" ON public."EvidenciasInbound"
                FOR EACH ROW WHEN (OLD."Estado" IS DISTINCT FROM NEW."Estado" OR OLD."ValidadaEnUtc" IS DISTINCT FROM NEW."ValidadaEnUtc")
                EXECUTE FUNCTION public.resuelve_revision_identidad();
            CREATE TRIGGER "TR_GeneracionIdentidad" AFTER UPDATE OF "Dni" ON public."Trabajadores"
                FOR EACH ROW EXECUTE FUNCTION public.registra_generacion_identidad();
            CREATE TRIGGER "TR_GeneracionCarne" AFTER INSERT OR UPDATE OF "Serie" ON public."CredencialesAcceso"
                FOR EACH ROW EXECUTE FUNCTION public.sella_generacion_carne();
            -- Al confirmar de nuevo con lectura vigente, trasladar el testigo diferido a la
            -- versión de la copia. Si aún falta lectura, la cola se hará visible al recuperarla.
            CREATE FUNCTION public.renueva_revision_al_confirmar() RETURNS trigger
            LANGUAGE plpgsql SECURITY INVOKER SET search_path = pg_catalog, pg_temp AS $$
            DECLARE
                hoy date := (clock_timestamp() AT TIME ZONE 'Europe/Madrid')::date;
            BEGIN
                IF NOT EXISTS (SELECT FROM public."ColaRevisionIdentidad" q
                    WHERE q."TenantId"=NEW."TenantTceId" AND q."TenantOrigenId"=NEW."TenantId"
                      AND q."TrabajadorOrigenId"=NEW."TrabajadorId") THEN
                    RETURN NEW;
                END IF;
                PERFORM 1 FROM public."Trabajadores" t
                 WHERE t."TenantId"=NEW."TenantId" AND t."Id"=NEW."TrabajadorId" FOR SHARE;
                WITH renovadas AS (
                    UPDATE public."EvidenciasInbound" e SET "Version"=public.app_inbound_nuevo_id()
                      FROM public."ContratosAcceso" c
                      JOIN public."CortesRevisionIdentidad" k ON k."TenantId"=c."TenantId"
                       AND k."ClienteEmpresarialId"=c."ClienteEmpresarialId"
                       AND k."TenantOrigenId"=NEW."TenantId" AND k."TrabajadorOrigenId"=NEW."TrabajadorId"
                      JOIN LATERAL public.app_inbound_lectura_del_contrato(c."TenantId",c."Id",hoy) l
                        ON l.tenant_contratista=NEW."TenantId" AND l.centro_id=NEW."CentroId"
                     WHERE c."TenantId"=NEW."TenantTceId" AND c."Id"=NEW."ContratoAccesoId"
                       AND NEW."TrabajadorId" IN (SELECT x FROM public.app_inbound_trabajadores_del_contrato(
                           NEW."TenantId",c."TenantId",c."Id",l.centro_id) x)
                       AND e."TenantId"=c."TenantId" AND e."ContratoAccesoId"=c."Id"
                       AND e."TenantOrigenId"=NEW."TenantId" AND e."TrabajadorOrigenId"=NEW."TrabajadorId"
                       AND e."Estado"='Aceptada' AND NOT e."EstaEliminado"
                       AND EXISTS (SELECT FROM public."ColaRevisionIdentidad" q
                            WHERE q."TenantId"=e."TenantId" AND q."EvidenciaId"=e."Id"
                              AND q."Generacion"=k."Generacion" AND q."TestigoDiferido" IS NOT NULL
                              AND q."ClienteEmpresarialId"=c."ClienteEmpresarialId"
                              AND q."TenantOrigenId"=e."TenantOrigenId" AND q."TrabajadorOrigenId"=e."TrabajadorOrigenId")
                    RETURNING e."TenantId",c."ClienteEmpresarialId",e."Id",e."Version",k."Generacion"
                )
                INSERT INTO public."ColaRevisionIdentidad"
                    ("TenantId","ClienteEmpresarialId","TenantOrigenId","TrabajadorOrigenId","EvidenciaId","Generacion","VersionEvidencia")
                SELECT r."TenantId",r."ClienteEmpresarialId",NEW."TenantId",NEW."TrabajadorId",r."Id",r."Generacion",r."Version"
                  FROM renovadas r
                ON CONFLICT ("TenantId","EvidenciaId","Generacion") DO UPDATE
                   SET "VersionEvidencia"=EXCLUDED."VersionEvidencia", "TestigoDiferido"=NULL;
                RETURN NEW;
            END $$;
            REVOKE ALL ON FUNCTION public.renueva_revision_al_confirmar()
                FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
            CREATE TRIGGER "TR_RenuevaRevisionAlConfirmar" AFTER UPDATE OF "Estado"
                ON public."AsignacionesTrabajadorContratoAcceso" FOR EACH ROW
                WHEN (OLD."Estado" IS DISTINCT FROM NEW."Estado" AND NEW."Estado"='Confirmada' AND NEW."RetiradaEnUtc" IS NULL)
                EXECUTE FUNCTION public.renueva_revision_al_confirmar();
            DO $cambio$
            DECLARE
                cuerpo text;
                previo text;
                origen text;
                destino text;
            BEGIN
                SELECT pg_catalog.pg_get_functiondef(p.oid) INTO STRICT cuerpo
                  FROM pg_catalog.pg_proc p
                 WHERE p.oid = 'public.app_inbound_tec_credenciales()'::regprocedure
                   AND pg_catalog.pg_get_userbyid(p.proowner) = current_user AND p.prosecdef;
                -- Solo el EXISTS de disponible coteja el DNI. El otro EXISTS conserva la fila
                -- del Trabajador vivo aunque la serie ya no sirva para firmar el carné.
                origen := $antes$AND pg_catalog.regexp_replace($antes$;
                destino := $despues$AND (t."FechaBajaEmpresa" IS NULL OR t."FechaBajaEmpresa" >= v_hoy)
                       AND COALESCE((SELECT g."Generacion" FROM public."GeneracionesIdentidad" g
                        WHERE g."TenantId"=t."TenantId" AND g."TrabajadorId"=t."Id"),0) =
                    COALESCE((SELECT s."Generacion" FROM public."GeneracionesCarne" s
                        WHERE s."TenantId"=cr."TenantId" AND s."CredencialId"=cr."Id" AND s."Serie"=cr."Serie"),0)
                       AND pg_catalog.regexp_replace($despues$;
                previo := cuerpo;
                cuerpo := replace(cuerpo, origen, destino);
                IF cuerpo = previo OR length(cuerpo) - length(previo) <> length(destino) - length(origen) THEN
                    RAISE EXCEPTION 'Definición inesperada en public.app_inbound_tec_credenciales(), paso 1';
                END IF;
                origen := $antes$e."TrabajadorOrigenId" = v."TrabajadorOrigenId"$antes$;
                destino := $despues$e."TrabajadorOrigenId" = v."TrabajadorOrigenId"
            AND NOT EXISTS (SELECT FROM public."ColaRevisionIdentidad" pendiente
                WHERE pendiente."TenantId"=e."TenantId" AND pendiente."EvidenciaId"=e."Id")$despues$;
                previo := cuerpo;
                cuerpo := replace(cuerpo, origen, destino);
                IF cuerpo = previo OR length(cuerpo) - length(previo) <> 1 * (length(destino) - length(origen)) THEN
                    RAISE EXCEPTION 'No se localizó el filtro de evidencia del carné';
                END IF;
                EXECUTE cuerpo;
                SELECT pg_catalog.pg_get_functiondef(p.oid) INTO STRICT cuerpo
                  FROM pg_catalog.pg_proc p
                 WHERE p.oid = 'public.app_inbound_tec_veredictos_v4()'::regprocedure
                   AND pg_catalog.pg_get_userbyid(p.proowner) = current_user AND p.prosecdef;
                origen := $antes$WHERE NOT (e."SoloConclusionAptitud" AND (e."Estado"$antes$;
                destino := $despues$WHERE NOT EXISTS (SELECT FROM public."ColaRevisionIdentidad" qi
                WHERE qi."TenantId"=e."TenantId" AND qi."EvidenciaId"=e."Id" AND e."Estado"='Aceptada')
            AND NOT (e."SoloConclusionAptitud" AND (e."Estado"$despues$;
                previo := cuerpo;
                cuerpo := replace(cuerpo, origen, destino);
                IF cuerpo = previo OR length(cuerpo) - length(previo) <> length(destino) - length(origen) THEN
                    RAISE EXCEPTION 'No se localizó el filtro de aceptación de app_inbound_tec_veredictos_v4';
                END IF;
                EXECUTE cuerpo;
            END $cambio$;
            DO $cambio$
            DECLARE
                cuerpo text;
                previo text;
                origen text;
                destino text;
            BEGIN
                SELECT pg_catalog.pg_get_functiondef(p.oid) INTO STRICT cuerpo
                  FROM pg_catalog.pg_proc p
                 WHERE p.oid = 'public.app_inbound_tce_coteja_identidad(uuid,uuid,uuid,uuid)'::regprocedure
                   AND pg_catalog.pg_get_userbyid(p.proowner) = current_user AND p.prosecdef;
                origen := $antes$IF p_evidencia IS NULL THEN$antes$;
                destino := $despues$IF p_trabajador IS NOT NULL AND NOT pg_catalog.current_setting('transaction_read_only')::boolean THEN
                    PERFORM 1 FROM public."Trabajadores" t
                     WHERE t."TenantId"=p_tec AND t."Id"=p_trabajador
                       AND EXISTS (SELECT FROM public.app_inbound_tce_asignaciones_confirmadas(p_tec,p_centro,p_trabajador))
                     FOR SHARE;
                END IF;
                IF p_evidencia IS NULL THEN$despues$;
                previo := cuerpo;
                cuerpo := replace(cuerpo, origen, destino);
                IF cuerpo = previo OR length(cuerpo) - length(previo) <> (CASE WHEN origen LIKE 'IF p_evidencia%' OR origen LIKE 'IF p_trabajador%' THEN 1 ELSE 2 END) * (length(destino) - length(origen)) THEN
                    RAISE EXCEPTION 'Definición inesperada en public.app_inbound_tce_coteja_identidad(uuid,uuid,uuid,uuid), paso 1';
                END IF;
                origen := $antes$t."TenantId" = p_tec AND t."Id" = a."TrabajadorId"$antes$;
                destino := $despues$t."TenantId" = p_tec AND t."Id" = a."TrabajadorId" AND (t."FechaBajaEmpresa" IS NULL OR t."FechaBajaEmpresa" >=
                                   (clock_timestamp() AT TIME ZONE 'Europe/Madrid')::date)$despues$;
                previo := cuerpo;
                cuerpo := replace(cuerpo, origen, destino);
                IF cuerpo = previo OR length(cuerpo) - length(previo) <> (CASE WHEN origen LIKE 'IF p_evidencia%' OR origen LIKE 'IF p_trabajador%' THEN 1 ELSE 2 END) * (length(destino) - length(origen)) THEN
                    RAISE EXCEPTION 'Definición inesperada en public.app_inbound_tce_coteja_identidad(uuid,uuid,uuid,uuid), paso 2';
                END IF;
                origen := $antes$AND (pg_catalog.regexp_replace($antes$;
                destino := $despues$AND (NOT (COALESCE((SELECT g."Generacion" FROM public."GeneracionesIdentidad" g
                        WHERE g."TenantId"=t."TenantId" AND g."TrabajadorId"=t."Id"),0) =
                    COALESCE((SELECT s."Generacion" FROM public."GeneracionesCarne" s
                        WHERE s."TenantId"=cr."TenantId" AND s."CredencialId"=cr."Id" AND s."Serie"=cr."Serie"),0)) OR
                          (pg_catalog.regexp_replace($despues$;
                previo := cuerpo;
                cuerpo := replace(cuerpo, origen, destino);
                IF cuerpo = previo OR length(cuerpo) - length(previo) <> (CASE WHEN origen LIKE 'IF p_evidencia%' OR origen LIKE 'IF p_trabajador%' THEN 1 ELSE 2 END) * (length(destino) - length(origen)) THEN
                    RAISE EXCEPTION 'Definición inesperada en public.app_inbound_tce_coteja_identidad(uuid,uuid,uuid,uuid), paso 3';
                END IF;
                origen := $antes$) IS NOT TRUE),$antes$;
                destino := $despues$) IS NOT TRUE)),$despues$;
                previo := cuerpo;
                cuerpo := replace(cuerpo, origen, destino);
                IF cuerpo = previo OR length(cuerpo) - length(previo) <> (CASE WHEN origen LIKE 'IF p_evidencia%' OR origen LIKE 'IF p_trabajador%' THEN 1 ELSE 2 END) * (length(destino) - length(origen)) THEN
                    RAISE EXCEPTION 'Definición inesperada en public.app_inbound_tce_coteja_identidad(uuid,uuid,uuid,uuid), paso 4';
                END IF;
                origen := $antes$e."ContratoAccesoId" = a."ContratoAccesoId" AND e."TrabajadorOrigenId" = a."TrabajadorId"$antes$;
                destino := $despues$e."ContratoAccesoId" = a."ContratoAccesoId" AND e."TrabajadorOrigenId" = a."TrabajadorId"
            AND NOT EXISTS (SELECT FROM public."ColaRevisionIdentidad" pendiente
                WHERE pendiente."TenantId"=e."TenantId" AND pendiente."EvidenciaId"=e."Id")$despues$;
                previo := cuerpo;
                cuerpo := replace(cuerpo, origen, destino);
                IF cuerpo = previo OR length(cuerpo) - length(previo) <> 2 * (length(destino) - length(origen)) THEN
                    RAISE EXCEPTION 'No se localizó el filtro de evidencia del carné';
                END IF;
                EXECUTE cuerpo;
            END $cambio$;
            """);
        migrationBuilder.Sql(AjustarCotejoSalida(SalidaAnterior, SalidaConGeneracion));
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            LOCK TABLE public."ConfiguracionesInboundTenant", public."CambiosConfiguracionInbound",
                public."Trabajadores", public."CredencialesAcceso" IN ACCESS EXCLUSIVE MODE;
            DO $$
            BEGIN
                IF EXISTS (SELECT FROM public."ConfiguracionesInboundTenant" WHERE cardinality("RevalidacionIdentidad") > 0)
                   OR EXISTS (SELECT FROM public."CambiosConfiguracionInbound" WHERE "ClienteEmpresarialId" IS NOT NULL)
                   OR EXISTS (SELECT FROM public."GeneracionesIdentidad")
                   OR EXISTS (SELECT FROM public."ColaRevisionIdentidad") THEN
                    RAISE EXCEPTION 'No se pueden perder ajustes, historial ni generaciones de identidad';
                END IF;
            END $$;
            ALTER TABLE public."CambiosConfiguracionInbound" DROP CONSTRAINT "CK_CambiosConfiguracionInbound_Ajuste", ADD CONSTRAINT "CK_CambiosConfiguracionInbound_Ajuste" CHECK ("Ajuste" IN ('C-1', 'C-2', 'C-3', 'C-4', 'C-5', 'C-6', 'C-7', 'C-8', 'C-9', 'C-10', 'AltaPorCif', 'AltaSubcontratacion', 'PlazoRegistrosAccesoDias'));
            ALTER TABLE public."CambiosConfiguracionInbound" DROP CONSTRAINT "CK_CambiosConfiguracionInbound_ValoresDelAjuste", ADD CONSTRAINT "CK_CambiosConfiguracionInbound_ValoresDelAjuste" CHECK (CASE WHEN "Ajuste" = 'AltaPorCif' THEN "ValorAnterior" IN ('ConAceptacion', 'Automatica') AND "ValorNuevo" IN ('ConAceptacion', 'Automatica') WHEN "Ajuste" = 'AltaSubcontratacion' THEN "ValorAnterior" IN ('RequiereConfirmacion', 'Directa') AND "ValorNuevo" IN ('RequiereConfirmacion', 'Directa') WHEN "Ajuste" = 'PlazoRegistrosAccesoDias' THEN (CASE WHEN "ValorAnterior" ~ '^[1-9][0-9]{0,9}$' THEN "ValorAnterior"::bigint <= 2147483647 ELSE "ValorAnterior" = 'SinConfigurar' END) AND (CASE WHEN "ValorNuevo" ~ '^[1-9][0-9]{0,9}$' THEN "ValorNuevo"::bigint <= 2147483647 ELSE "ValorNuevo" = 'SinConfigurar' END) ELSE "ValorAnterior" IN ('Apagada', 'SoloProponer', 'Activa') AND "ValorNuevo" IN ('Apagada', 'SoloProponer', 'Activa') END);
            DO $cambio$
            DECLARE
                cuerpo text;
                previo text;
                origen text;
                destino text;
            BEGIN
                SELECT pg_catalog.pg_get_functiondef(p.oid) INTO STRICT cuerpo
                  FROM pg_catalog.pg_proc p
                 WHERE p.oid = 'public.app_inbound_tec_credenciales()'::regprocedure
                   AND pg_catalog.pg_get_userbyid(p.proowner) = current_user AND p.prosecdef;
                origen := $antes$e."TrabajadorOrigenId" = v."TrabajadorOrigenId"
            AND NOT EXISTS (SELECT FROM public."ColaRevisionIdentidad" pendiente
                WHERE pendiente."TenantId"=e."TenantId" AND pendiente."EvidenciaId"=e."Id")$antes$;
                destino := $despues$e."TrabajadorOrigenId" = v."TrabajadorOrigenId"$despues$;
                previo := cuerpo;
                cuerpo := replace(cuerpo, origen, destino);
                IF cuerpo = previo OR length(cuerpo) - length(previo) <> 1 * (length(destino) - length(origen)) THEN
                    RAISE EXCEPTION 'No se localizó el filtro de evidencia del carné';
                END IF;
                origen := $antes$AND (t."FechaBajaEmpresa" IS NULL OR t."FechaBajaEmpresa" >= v_hoy)
                       AND COALESCE((SELECT g."Generacion" FROM public."GeneracionesIdentidad" g
                        WHERE g."TenantId"=t."TenantId" AND g."TrabajadorId"=t."Id"),0) =
                    COALESCE((SELECT s."Generacion" FROM public."GeneracionesCarne" s
                        WHERE s."TenantId"=cr."TenantId" AND s."CredencialId"=cr."Id" AND s."Serie"=cr."Serie"),0)
                       AND pg_catalog.regexp_replace($antes$;
                destino := $despues$AND pg_catalog.regexp_replace($despues$;
                previo := cuerpo;
                cuerpo := replace(cuerpo, origen, destino);
                IF cuerpo = previo OR length(cuerpo) - length(previo) <> length(destino) - length(origen) THEN
                    RAISE EXCEPTION 'Definición inesperada en public.app_inbound_tec_credenciales(), paso 1';
                END IF;
                EXECUTE cuerpo;
                SELECT pg_catalog.pg_get_functiondef(p.oid) INTO STRICT cuerpo
                  FROM pg_catalog.pg_proc p
                 WHERE p.oid = 'public.app_inbound_tec_veredictos_v4()'::regprocedure
                   AND pg_catalog.pg_get_userbyid(p.proowner) = current_user AND p.prosecdef;
                origen := $antes$WHERE NOT EXISTS (SELECT FROM public."ColaRevisionIdentidad" qi
                WHERE qi."TenantId"=e."TenantId" AND qi."EvidenciaId"=e."Id" AND e."Estado"='Aceptada')
            AND NOT (e."SoloConclusionAptitud" AND (e."Estado"$antes$;
                destino := $despues$WHERE NOT (e."SoloConclusionAptitud" AND (e."Estado"$despues$;
                previo := cuerpo;
                cuerpo := replace(cuerpo, origen, destino);
                IF cuerpo = previo OR length(cuerpo) - length(previo) <> length(destino) - length(origen) THEN
                    RAISE EXCEPTION 'No se localizó el filtro de aceptación de app_inbound_tec_veredictos_v4';
                END IF;
                EXECUTE cuerpo;
            END $cambio$;
            DO $cambio$
            DECLARE
                cuerpo text;
                previo text;
                origen text;
                destino text;
            BEGIN
                SELECT pg_catalog.pg_get_functiondef(p.oid) INTO STRICT cuerpo
                  FROM pg_catalog.pg_proc p
                 WHERE p.oid = 'public.app_inbound_tce_coteja_identidad(uuid,uuid,uuid,uuid)'::regprocedure
                   AND pg_catalog.pg_get_userbyid(p.proowner) = current_user AND p.prosecdef;
                origen := $antes$e."ContratoAccesoId" = a."ContratoAccesoId" AND e."TrabajadorOrigenId" = a."TrabajadorId"
            AND NOT EXISTS (SELECT FROM public."ColaRevisionIdentidad" pendiente
                WHERE pendiente."TenantId"=e."TenantId" AND pendiente."EvidenciaId"=e."Id")$antes$;
                destino := $despues$e."ContratoAccesoId" = a."ContratoAccesoId" AND e."TrabajadorOrigenId" = a."TrabajadorId"$despues$;
                previo := cuerpo;
                cuerpo := replace(cuerpo, origen, destino);
                IF cuerpo = previo OR length(cuerpo) - length(previo) <> 2 * (length(destino) - length(origen)) THEN
                    RAISE EXCEPTION 'No se localizó el filtro de evidencia del carné';
                END IF;
                origen := $antes$) IS NOT TRUE)),$antes$;
                destino := $despues$) IS NOT TRUE),$despues$;
                previo := cuerpo;
                cuerpo := replace(cuerpo, origen, destino);
                IF cuerpo = previo OR length(cuerpo) - length(previo) <> (CASE WHEN origen LIKE 'IF p_evidencia%' OR origen LIKE 'IF p_trabajador%' THEN 1 ELSE 2 END) * (length(destino) - length(origen)) THEN
                    RAISE EXCEPTION 'Definición inesperada en public.app_inbound_tce_coteja_identidad(uuid,uuid,uuid,uuid), paso 1';
                END IF;
                origen := $antes$AND (NOT (COALESCE((SELECT g."Generacion" FROM public."GeneracionesIdentidad" g
                        WHERE g."TenantId"=t."TenantId" AND g."TrabajadorId"=t."Id"),0) =
                    COALESCE((SELECT s."Generacion" FROM public."GeneracionesCarne" s
                        WHERE s."TenantId"=cr."TenantId" AND s."CredencialId"=cr."Id" AND s."Serie"=cr."Serie"),0)) OR
                          (pg_catalog.regexp_replace($antes$;
                destino := $despues$AND (pg_catalog.regexp_replace($despues$;
                previo := cuerpo;
                cuerpo := replace(cuerpo, origen, destino);
                IF cuerpo = previo OR length(cuerpo) - length(previo) <> (CASE WHEN origen LIKE 'IF p_evidencia%' OR origen LIKE 'IF p_trabajador%' THEN 1 ELSE 2 END) * (length(destino) - length(origen)) THEN
                    RAISE EXCEPTION 'Definición inesperada en public.app_inbound_tce_coteja_identidad(uuid,uuid,uuid,uuid), paso 2';
                END IF;
                origen := $antes$t."TenantId" = p_tec AND t."Id" = a."TrabajadorId" AND (t."FechaBajaEmpresa" IS NULL OR t."FechaBajaEmpresa" >=
                                   (clock_timestamp() AT TIME ZONE 'Europe/Madrid')::date)$antes$;
                destino := $despues$t."TenantId" = p_tec AND t."Id" = a."TrabajadorId"$despues$;
                previo := cuerpo;
                cuerpo := replace(cuerpo, origen, destino);
                IF cuerpo = previo OR length(cuerpo) - length(previo) <> (CASE WHEN origen LIKE 'IF p_evidencia%' OR origen LIKE 'IF p_trabajador%' THEN 1 ELSE 2 END) * (length(destino) - length(origen)) THEN
                    RAISE EXCEPTION 'Definición inesperada en public.app_inbound_tce_coteja_identidad(uuid,uuid,uuid,uuid), paso 3';
                END IF;
                origen := $antes$IF p_trabajador IS NOT NULL AND NOT pg_catalog.current_setting('transaction_read_only')::boolean THEN
                    PERFORM 1 FROM public."Trabajadores" t
                     WHERE t."TenantId"=p_tec AND t."Id"=p_trabajador
                       AND EXISTS (SELECT FROM public.app_inbound_tce_asignaciones_confirmadas(p_tec,p_centro,p_trabajador))
                     FOR SHARE;
                END IF;
                IF p_evidencia IS NULL THEN$antes$;
                destino := $despues$IF p_evidencia IS NULL THEN$despues$;
                previo := cuerpo;
                cuerpo := replace(cuerpo, origen, destino);
                IF cuerpo = previo OR length(cuerpo) - length(previo) <> (CASE WHEN origen LIKE 'IF p_evidencia%' OR origen LIKE 'IF p_trabajador%' THEN 1 ELSE 2 END) * (length(destino) - length(origen)) THEN
                    RAISE EXCEPTION 'Definición inesperada en public.app_inbound_tce_coteja_identidad(uuid,uuid,uuid,uuid), paso 4';
                END IF;
                EXECUTE cuerpo;
            END $cambio$;
            """);
        migrationBuilder.Sql(AjustarCotejoSalida(SalidaConGeneracion, SalidaAnterior));
        migrationBuilder.Sql("""
            DROP TRIGGER "TR_RenuevaRevisionAlConfirmar" ON public."AsignacionesTrabajadorContratoAcceso";
            DROP FUNCTION public.renueva_revision_al_confirmar();
            DROP TRIGGER "TR_ResolucionIdentidad" ON public."EvidenciasInbound";
            DROP FUNCTION public.resuelve_revision_identidad();
            DROP TRIGGER "TR_VeredictosInbound_VerificaGeneracion" ON public."VeredictosInbound";
            DROP FUNCTION public.fija_generacion_veredicto();
            DROP FUNCTION public.app_inbound_bloquear_trabajador_del_documento(uuid,uuid,uuid,uuid);
            ALTER TABLE public."VeredictosInbound" DROP COLUMN "GeneracionIdentidadVista";
            DROP TRIGGER "TR_GeneracionIdentidad" ON public."Trabajadores";
            DROP TRIGGER "TR_GeneracionCarne" ON public."CredencialesAcceso";
            DROP TRIGGER "TR_ClientesRevalidacion" ON public."ConfiguracionesInboundTenant";
            DROP FUNCTION public.registra_generacion_identidad(), public.sella_generacion_carne(), public.valida_clientes_revalidacion();
            DROP POLICY aislamiento_tenant ON public."ColaRevisionIdentidad";
            DROP FUNCTION public.testigo_revision_diferida(uuid);
            DROP TABLE public."CortesRevisionIdentidad", public."ColaRevisionIdentidad", public."GeneracionesCarne", public."GeneracionesIdentidad";
            ALTER TABLE public."CambiosConfiguracionInbound" DROP COLUMN "ClienteEmpresarialId";
            ALTER TABLE public."ConfiguracionesInboundTenant" DROP COLUMN "RevalidacionIdentidad";
            """);
        migrationBuilder.Sql(FrenoAnterior);
    }
}
