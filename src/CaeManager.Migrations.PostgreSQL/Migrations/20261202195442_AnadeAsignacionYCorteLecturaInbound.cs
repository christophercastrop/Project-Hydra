using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>
    /// B-09a2 (CA-22, D-5): corte de la lectura entre Tenants al consentimiento único. Desde aquí el Tenant TCE lee los
    /// Documentos del Tenant TEC por un contrato de acceso solo con las cuatro condiciones, comprobadas en SQL dentro de las
    /// tres funciones <c>SECURITY DEFINER</c> de lectura: C1, consentimiento sin revocar del Tenant TEC; C2, sin revocación
    /// vigente para ese Tenant TCE; C3, contrato aceptado (el gate D10 de <c>app_inbound_tenant_contratista_del_contrato</c> y
    /// la confirmación vigente del par en estado Confirmado); C4, para los Documentos de un Trabajador, su asignación vigente a
    /// ese contrato y a su Centro actual (<c>AsignacionesTrabajadorContratoAcceso</c>, tabla nueva del Tenant TEC). La
    /// autorización M1 (<c>AutorizacionesLecturaDocumental</c>) deja de dar lectura, sin concesión interina; sus tablas y sus
    /// Commands se quedan hasta su retirada (B9-4). Añade además las dos funciones del Tenant TEC sobre los contratos vinculados
    /// a él: verlos, y aceptar o rechazar uno Pendiente de confirmar.
    /// <para>
    /// <b>Ranura anterior.</b> Las firmas y los tipos de retorno no cambian (<c>CREATE OR REPLACE</c>, mismos propietario y
    /// privilegios), así que la ranura vieja sigue leyendo, ya con la regla nueva. La traza admite las dos procedencias: la
    /// columna <c>AutorizacionId</c> pasa a nullable y <c>ConsentimientoId</c> es nueva, con exactamente una de las dos.
    /// </para>
    /// </summary>
    public partial class AnadeAsignacionYCorteLecturaInbound : Migration
    {
        // RLS, privilegios y disparador de AsignacionesTrabajadorContratoAcceso: el patrón de las tres tablas de
        // AnadeConsentimientoLecturaDocumental. Tabla del Tenant TEC con una sola política, así que el Tenant TCE nunca ve la
        // fila. Runtime: SELECT, INSERT y UPDATE solo de las dos columnas de la retirada; sin DELETE. Soporte TALVEG: SELECT,
        // dentro del Tenant de su contexto. Aprovisionamiento: nada. El disparador, sin SECURITY DEFINER y para cualquier rol:
        // la fila nace sin retirar, no cambia salvo por la retirada, y una vez retirada ya no cambia.
        public static readonly string TablaAsignaciones =
            """
            ALTER TABLE public."AsignacionesTrabajadorContratoAcceso" ENABLE ROW LEVEL SECURITY;
            ALTER TABLE ONLY public."AsignacionesTrabajadorContratoAcceso" FORCE ROW LEVEL SECURITY;
            CREATE POLICY aislamiento_tenant ON public."AsignacionesTrabajadorContratoAcceso"
                USING ("TenantId" = (SELECT public.app_ctx_tenant_id()))
                WITH CHECK ("TenantId" = (SELECT public.app_ctx_tenant_id()));
            REVOKE ALL ON TABLE public."AsignacionesTrabajadorContratoAcceso" FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
            GRANT SELECT, INSERT ON TABLE public."AsignacionesTrabajadorContratoAcceso" TO cae_app_runtime;
            GRANT UPDATE ("RetiradaPorUsuarioId", "RetiradaEnUtc") ON TABLE public."AsignacionesTrabajadorContratoAcceso" TO cae_app_runtime;
            GRANT SELECT ON TABLE public."AsignacionesTrabajadorContratoAcceso" TO cae_app_soporte;

            CREATE FUNCTION public.asignacion_trabajador_contrato_inmutable() RETURNS trigger
                LANGUAGE plpgsql
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
            BEGIN
                IF TG_OP = 'INSERT' THEN
                    IF NEW."RetiradaEnUtc" IS NOT NULL OR NEW."RetiradaPorUsuarioId" IS NOT NULL THEN
                        RAISE EXCEPTION 'La asignación % nace vigente: la retirada es su transición, no un dato del alta.', NEW."Id"
                            USING ERRCODE = 'check_violation';
                    END IF;
                    RETURN NEW;
                END IF;
                IF OLD."RetiradaEnUtc" IS NOT NULL THEN
                    RAISE EXCEPTION 'La asignación % está retirada: la fila ya no cambia.', OLD."Id"
                        USING ERRCODE = 'check_violation';
                END IF;
                IF NEW."Id" IS DISTINCT FROM OLD."Id"
                   OR NEW."TenantId" IS DISTINCT FROM OLD."TenantId"
                   OR NEW."TenantTceId" IS DISTINCT FROM OLD."TenantTceId"
                   OR NEW."ContratoAccesoId" IS DISTINCT FROM OLD."ContratoAccesoId"
                   OR NEW."CentroId" IS DISTINCT FROM OLD."CentroId"
                   OR NEW."TrabajadorId" IS DISTINCT FROM OLD."TrabajadorId"
                   OR NEW."AsignadaPorUsuarioId" IS DISTINCT FROM OLD."AsignadaPorUsuarioId"
                   OR NEW."AsignadaEnUtc" IS DISTINCT FROM OLD."AsignadaEnUtc"
                THEN
                    RAISE EXCEPTION 'La asignación % no cambia lo que asignó: se retira y se asigna otra vez.', OLD."Id"
                        USING ERRCODE = 'check_violation';
                END IF;
                RETURN NEW;
            END;
            $$;
            CREATE TRIGGER "TR_AsignacionesTrabajadorContrato_Inmutable" BEFORE INSERT OR UPDATE ON public."AsignacionesTrabajadorContratoAcceso" FOR EACH ROW EXECUTE FUNCTION public.asignacion_trabajador_contrato_inmutable();
            """.ReplaceLineEndings("\n");

        // Las dos auxiliares nuevas: sin SECURITY DEFINER y sin EXECUTE para nadie salvo el propietario; las llaman las tres
        // funciones públicas, que ya corren como él. app_inbound_autorizacion_aplicable y app_inbound_documentos_del_alcance
        // (M1) no se tocan: quedan sin uso hasta la retirada de M1.
        //   app_inbound_lectura_del_contrato: una fila si el contrato C de p_lector cumple C1 a C3. El gate D10 es la función
        //     de siempre, sin cambios. Devuelve el Tenant TEC, el consentimiento que ampara la lectura y el Centro actual de C.
        //     El consentimiento no se liga a la revocación del par: una revocación para el Tenant TCE sobrevive a una
        //     revocación global seguida de un consentimiento nuevo (Chris, 2026-12-02).
        //   app_inbound_documentos_del_contrato: los mismos filtros de Documento que app_inbound_documentos_del_alcance
        //     (LecturaInboundEmpresaPropiaUnica: no eliminado, no anonimizado, no sustituido, salud solo si es de solo
        //     conclusión de aptitud, y los de Empresa solo de una Empresa propia única no eliminada). Los de Empresa, siempre
        //     (CA-22: documentos generales; ya no hay IncluyeDocumentosEmpresa). Los de un Trabajador, solo con su asignación
        //     vigente a C y al Centro actual de C, y si no está eliminado ni anonimizado (C4). Una asignación inventada no da
        //     nada: exige el Tenant TCE que lee, el contrato que se lee y el Centro que el contrato tiene hoy.
        //
        // Las tres funciones públicas: misma firma, mismo retorno, mismos SECURITY DEFINER y search_path. Empiezan con la
        // guardia de FalloCerradoLecturaInbound (texto literal, justo después del BEGIN, que esa migración busca) y la del
        // contexto firmado. La traza va con AutorizacionId NULL y el ConsentimientoId. En READ COMMITTED cada sentencia de
        // plpgsql toma su instantánea, así que la comprobación previa (v_lec) solo sirve para salir pronto: las tres resuelven
        // C1 a C4 en la misma sentencia que devuelve las filas, volviendo a llamar a app_inbound_lectura_del_contrato dentro
        // de ella (STABLE: usa la instantánea de la sentencia) y exigiendo el mismo Tenant TEC, consentimiento y Centro. En las
        // dos que leen Documentos la traza se inserta en esa misma sentencia (CTE): sin lectura no queda traza, y una
        // revocación, un rechazo del par o una retirada confirmados entre la comprobación previa y la lectura la cortan entera.
        // app_inbound_autorizacion_del_contrato devuelve una fila solo si se cumplen C1 a C3, y ninguna si no (B9-3: «Sin
        // autorización de reutilización», sin decir el motivo al Tenant TCE). Del consentimiento no devuelve nada: ni su id
        // (un UUID v7 lleva el instante en que se otorgó, y cambiaría al revocar y consentir de nuevo) ni su fecha. Su
        // "AutorizacionId" es el id del propio contrato y su "VigenciaDesde" el inicio del contrato, datos que el Tenant TCE
        // ya tiene: deuda de nombre declarada, que se va con la retirada de M1. La traza del Tenant TEC sí guarda el
        // consentimiento que amparó cada lectura.
        public static readonly string CorteLectura =
            """
            CREATE FUNCTION public.app_inbound_lectura_del_contrato(p_lector uuid, p_contrato uuid, p_hoy date)
                RETURNS TABLE(tenant_contratista uuid, consentimiento_id uuid, centro_id uuid)
                LANGUAGE sql STABLE
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
              SELECT c."TenantContratistaId", co."Id", c."CentroId"
                FROM public."ContratosAcceso" c
                JOIN public."ConsentimientosLecturaDocumental" co
                  ON co."TenantId" = c."TenantContratistaId" AND co."RevocadoEnUtc" IS NULL
               WHERE c."TenantId" = p_lector
                 AND c."Id" = p_contrato
                 AND c."TenantContratistaId" = public.app_inbound_tenant_contratista_del_contrato(p_lector, p_contrato, p_hoy)
                 AND EXISTS (SELECT 1 FROM public."ConfirmacionesTenantTce" cf
                              WHERE cf."TenantId" = c."TenantContratistaId" AND cf."TenantTceId" = p_lector
                                AND cf."Estado" = 'Confirmado' AND cf."SustituidaEnUtc" IS NULL)
                 AND NOT EXISTS (SELECT 1 FROM public."RevocacionesLecturaTenantTce" r
                                  WHERE r."TenantId" = c."TenantContratistaId" AND r."TenantTceId" = p_lector
                                    AND r."RestablecidaEnUtc" IS NULL);
            $$;

            CREATE FUNCTION public.app_inbound_documentos_del_contrato(p_tenant uuid, p_lector uuid, p_contrato uuid, p_centro uuid)
                RETURNS SETOF uuid
                LANGUAGE sql STABLE
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
              SELECT d."Id"
                FROM public."Documentos" d
                JOIN public."TiposDocumento" td ON td."TenantId" = d."TenantId" AND td."Id" = d."TipoDocumentoId"
               WHERE d."TenantId" = p_tenant
                 AND NOT d."EstaEliminado"
                 AND d."AnonimizadoEnUtc" IS NULL
                 AND d."SustituidoEnUtc" IS NULL
                 AND (td."Sensibilidad" <> 'CategoriaEspecialSalud' OR td."SoloConclusionAptitud")
                 AND ((d."EmpresaId" IS NOT NULL
                       AND EXISTS (SELECT 1 FROM public."Empresas" e
                                    WHERE e."TenantId" = p_tenant AND e."Id" = d."EmpresaId"
                                      AND e."EsPropia" AND NOT e."EstaEliminado")
                       AND (SELECT count(*) FROM public."Empresas" e2
                             WHERE e2."TenantId" = p_tenant AND e2."EsPropia" AND NOT e2."EstaEliminado") = 1)
                      OR (d."TrabajadorId" IS NOT NULL
                          AND EXISTS (SELECT 1 FROM public."AsignacionesTrabajadorContratoAcceso" a
                                        JOIN public."Trabajadores" t ON t."TenantId" = a."TenantId" AND t."Id" = a."TrabajadorId"
                                       WHERE a."TenantId" = p_tenant AND a."TenantTceId" = p_lector
                                         AND a."ContratoAccesoId" = p_contrato AND a."CentroId" = p_centro
                                         AND a."RetiradaEnUtc" IS NULL
                                         AND a."TrabajadorId" = d."TrabajadorId"
                                         AND NOT t."EstaEliminado" AND t."AnonimizadoEnUtc" IS NULL)));
            $$;

            REVOKE ALL ON FUNCTION public.app_inbound_lectura_del_contrato(uuid, uuid, date) FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
            REVOKE ALL ON FUNCTION public.app_inbound_documentos_del_contrato(uuid, uuid, uuid, uuid) FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;

            CREATE OR REPLACE FUNCTION public.app_inbound_autorizacion_del_contrato(p_contrato uuid)
                RETURNS TABLE("AutorizacionId" uuid, "VigenciaDesde" date, "VigenciaHasta" date, "Revocada" boolean,
                              "VigenteHoy" boolean, "IncluyeDocumentosEmpresa" boolean, "Trabajadores" integer)
                LANGUAGE plpgsql SECURITY DEFINER
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
            #variable_conflict use_column
            DECLARE
                v_lector uuid;
                v_hoy date;
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles
                                WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                    RAISE EXCEPTION 'El rol % no evita la RLS: la lectura Inbound no puede comprobar los datos del Tenant propietario', current_user;
                END IF;
                IF NOT COALESCE(public.app_ctx_valido(), false) OR public.app_ctx_tenant_id() IS NULL OR public.app_ctx_usuario_id() IS NULL THEN
                    RAISE EXCEPTION 'Sin contexto firmado con Tenant y usuario: no se lee nada de otro Tenant.' USING ERRCODE = '42501';
                END IF;
                v_lector := public.app_ctx_tenant_id();
                v_hoy := (pg_catalog.now() AT TIME ZONE 'Europe/Madrid')::date;
                RETURN QUERY
                    SELECT c."Id", c."FechaInicio", NULL::date, false, true, true,
                           (SELECT pg_catalog.count(*)::integer FROM public."AsignacionesTrabajadorContratoAcceso" a
                              JOIN public."Trabajadores" t ON t."TenantId" = a."TenantId" AND t."Id" = a."TrabajadorId"
                             WHERE a."TenantId" = l.tenant_contratista AND a."TenantTceId" = v_lector
                               AND a."ContratoAccesoId" = p_contrato AND a."CentroId" = l.centro_id
                               AND a."RetiradaEnUtc" IS NULL
                               AND NOT t."EstaEliminado" AND t."AnonimizadoEnUtc" IS NULL)
                      FROM public.app_inbound_lectura_del_contrato(v_lector, p_contrato, v_hoy) l
                      JOIN public."ContratosAcceso" c ON c."TenantId" = v_lector AND c."Id" = p_contrato;
            END;
            $$;

            CREATE OR REPLACE FUNCTION public.app_inbound_documentos_autorizados(p_contrato uuid)
                RETURNS TABLE("DocumentoId" uuid, "TrabajadorId" uuid, "TrabajadorNombre" text, "TrabajadorApellidos" text,
                              "TrabajadorDni" text, "TipoDocumentoNombre" text, "FechaEmision" date, "FechaVencimiento" date,
                              "EstadoVigencia" integer, "SoloConclusionAptitud" boolean, "SubidoPorQuienLee" boolean)
                LANGUAGE plpgsql SECURITY DEFINER
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
            #variable_conflict use_column
            DECLARE
                v_lector uuid;
                v_usuario uuid;
                v_hoy date;
                v_lec record;
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles
                                WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                    RAISE EXCEPTION 'El rol % no evita la RLS: la lectura Inbound no puede comprobar los datos del Tenant propietario', current_user;
                END IF;
                IF NOT COALESCE(public.app_ctx_valido(), false) OR public.app_ctx_tenant_id() IS NULL OR public.app_ctx_usuario_id() IS NULL THEN
                    RAISE EXCEPTION 'Sin contexto firmado con Tenant y usuario: no se lee nada de otro Tenant.' USING ERRCODE = '42501';
                END IF;
                v_lector := public.app_ctx_tenant_id();
                v_usuario := public.app_ctx_usuario_id();
                v_hoy := (pg_catalog.now() AT TIME ZONE 'Europe/Madrid')::date;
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
                           AND l.centro_id = v_lec.centro_id),
                    traza AS (
                        INSERT INTO public."AccesosLecturaInbound" ("Id", "TenantId", "AutorizacionId", "ConsentimientoId", "ContratoAccesoId",
                                                                    "TenantLectorId", "TenantOrigenLectorId", "UsuarioId", "DocumentoId", "Tipo", "MomentoUtc")
                        SELECT public.app_inbound_nuevo_id(), v_lec.tenant_contratista, NULL::uuid, v_lec.consentimiento_id, p_contrato,
                               v_lector, NULLIF(public.app_ctx_tenant_origen_id(), v_lector), v_usuario, NULL::uuid, 'Listado', pg_catalog.now()
                          FROM lec)
                    SELECT d."Id", d."TrabajadorId", t."Nombre"::text, t."Apellidos"::text, t."Dni"::text, td."Nombre"::text,
                           d."FechaEmision", d."FechaVencimiento", d."EstadoVigencia", td."SoloConclusionAptitud",
                           COALESCE(d."SubidoPorUsuarioId" = v_usuario OR d."SubidoPorActorRealUsuarioId" = v_usuario, false)
                      FROM public."Documentos" d
                      JOIN public."TiposDocumento" td ON td."TenantId" = d."TenantId" AND td."Id" = d."TipoDocumentoId"
                      LEFT JOIN public."Trabajadores" t ON t."TenantId" = d."TenantId" AND t."Id" = d."TrabajadorId"
                     WHERE d."TenantId" = v_lec.tenant_contratista
                       AND EXISTS (SELECT 1 FROM lec)
                       AND d."Id" IN (SELECT public.app_inbound_documentos_del_contrato(
                                          v_lec.tenant_contratista, v_lector, p_contrato, v_lec.centro_id))
                     ORDER BY d."TrabajadorId" NULLS FIRST, td."Nombre", d."FechaEmision", d."Id";
            END;
            $$;

            CREATE OR REPLACE FUNCTION public.app_inbound_archivo_autorizado(p_contrato uuid, p_documento uuid)
                RETURNS TABLE("DocumentoId" uuid, "TenantPropietarioId" uuid, "ArchivoUrl" text, "SoloConclusionAptitud" boolean)
                LANGUAGE plpgsql SECURITY DEFINER
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
            #variable_conflict use_column
            DECLARE
                v_lector uuid;
                v_usuario uuid;
                v_hoy date;
                v_lec record;
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles
                                WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                    RAISE EXCEPTION 'El rol % no evita la RLS: la lectura Inbound no puede comprobar los datos del Tenant propietario', current_user;
                END IF;
                IF NOT COALESCE(public.app_ctx_valido(), false) OR public.app_ctx_tenant_id() IS NULL OR public.app_ctx_usuario_id() IS NULL THEN
                    RAISE EXCEPTION 'Sin contexto firmado con Tenant y usuario: no se lee nada de otro Tenant.' USING ERRCODE = '42501';
                END IF;
                v_lector := public.app_ctx_tenant_id();
                v_usuario := public.app_ctx_usuario_id();
                v_hoy := (pg_catalog.now() AT TIME ZONE 'Europe/Madrid')::date;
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
                           AND l.centro_id = v_lec.centro_id),
                    doc AS MATERIALIZED (
                        SELECT d."ArchivoUrl"::text AS archivo, td."SoloConclusionAptitud" AS solo_conclusion
                          FROM public."Documentos" d
                          JOIN public."TiposDocumento" td ON td."TenantId" = d."TenantId" AND td."Id" = d."TipoDocumentoId"
                         WHERE d."TenantId" = v_lec.tenant_contratista
                           AND d."Id" = p_documento
                           AND EXISTS (SELECT 1 FROM lec)
                           AND d."Id" IN (SELECT public.app_inbound_documentos_del_contrato(
                                              v_lec.tenant_contratista, v_lector, p_contrato, v_lec.centro_id))),
                    traza AS (
                        INSERT INTO public."AccesosLecturaInbound" ("Id", "TenantId", "AutorizacionId", "ConsentimientoId", "ContratoAccesoId",
                                                                    "TenantLectorId", "TenantOrigenLectorId", "UsuarioId", "DocumentoId", "Tipo", "MomentoUtc")
                        SELECT public.app_inbound_nuevo_id(), v_lec.tenant_contratista, NULL::uuid, v_lec.consentimiento_id, p_contrato,
                               v_lector, NULLIF(public.app_ctx_tenant_origen_id(), v_lector), v_usuario, p_documento, 'Apertura', pg_catalog.now()
                          FROM doc)
                    SELECT p_documento, v_lec.tenant_contratista, doc.archivo, doc.solo_conclusion FROM doc;
            END;
            $$;
            """.ReplaceLineEndings("\n");

        // Las dos funciones del Tenant TEC: contrato de app_inbound_tec_credenciales() (SECURITY DEFINER, search_path fijo,
        // falla cerrada sin propietario que evite la RLS, 42501 sin contexto firmado, EXECUTE solo para el runtime). El
        // Tenant TEC sale de app_ctx_tenant_id(), nunca de un parámetro. Un contrato vinculado al propio Tenant del contexto
        // (TenantId = TenantContratistaId) no cuenta: el Tenant TCE no se decide a sí mismo.
        //   app_inbound_tec_contratos_vinculados(): los contratos de acceso no eliminados de cualquier Tenant TCE vinculados
        //     al Tenant TEC del contexto, en cualquier estado. "NombreTce" es la razón social de la Empresa propia del Tenant
        //     TCE si tiene exactamente una no eliminada, y NULL si no: no se inventa (Chris, 2026-12-02). Nada de sus
        //     Trabajadores ni de sus Documentos. Devuelve
        //     "FechaCierreReal" porque el gate D10 corta la lectura en ella: sin el cierre real el Tenant TEC vería como en
        //     vigor un contrato ya cerrado (revisión de B-09b sobre 7fad61ca2).
        //   app_inbound_tec_decidir_contrato(p_contrato, p_aceptar): la transición de
        //     ContratoAcceso.ConfirmarPorTenantContratista (a Activo) o RechazarPorTenantContratista (a Rechazado), sin otra
        //     regla, solo sobre un contrato vinculado al Tenant TEC del contexto, no eliminado y Pendiente de confirmar.
        //     Renueva "Version", como ConcurrenciaOptimistaInterceptor en cada modificación (con un id de forma v7, porque
        //     gen_random_uuid() está vetado en migraciones nuevas). Devuelve el estado nuevo, o NULL si no había nada que
        //     decidir (p_aceptar NULL incluido). Solo decide un Administrador del Tenant TEC del contexto
        //     (app_es_administrador_del_tenant: cuenta de ese Tenant, con ese rol y sin bloqueo): la coordenada de Tenant
        //     no es autoridad, y un rechazo es irreversible (revisor-puente Opus sobre 070303e35). La Application de
        //     B-09b repite la comprobación, niega la decisión bajo impersonación y deja la auditoría de la transición,
        //     que la base no escribe; también orquesta «confirmar el par activa los Pendientes».
        // Las dos exigen la línea Inbound vigente del Tenant TCE (DN-7), como app_inbound_tec_credenciales: sin ella el Tenant
        // TEC no ve ni decide nada de ese Tenant TCE.
        // TR_ContratosAcceso_RechazoFinal: el contrato es una fila del Tenant TCE, que la escribe bajo el runtime; sin el
        // disparador podría devolver a Activo un contrato que el Tenant TEC rechazó. Rechazado es final para cualquier rol,
        // como en el dominio (ContratoAcceso.RechazarPorTenantContratista). Lo que la base NO impide es que el Tenant TCE
        // dé de alta otro contrato con el mismo Tenant TEC: lo que el Tenant TEC controla de verdad es su consentimiento, la
        // confirmación del par, la revocación y a qué contrato asigna cada Trabajador. Por eso el mismo disparador hace
        // inmutable el Id del contrato (segunda opinión de Codex sobre 070303e35): sin eso el Tenant TCE cambiaría el Id del
        // Rechazado y daría de alta uno Activo con el Id original, que heredaría las asignaciones del Tenant TEC (C4). El
        // runtime no tiene DELETE sobre la tabla, así que no hay otra forma de liberar un Id.
        public static readonly string FuncionesTec =
            """
            CREATE FUNCTION public.app_inbound_tec_contratos_vinculados()
                RETURNS TABLE("ContratoAccesoId" uuid, "TenantTceId" uuid, "NombreTce" text, "CentroId" uuid, "CentroNombre" text,
                              "Estado" text, "FechaInicio" date, "FechaFin" date, "FechaCierreReal" date)
                LANGUAGE plpgsql VOLATILE SECURITY DEFINER
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
            #variable_conflict use_column
            DECLARE
                v_tec uuid;
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles
                                WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                    RAISE EXCEPTION 'El rol % no evita la RLS: la lectura Inbound no puede comprobar los datos del Tenant propietario', current_user;
                END IF;
                IF NOT COALESCE(public.app_ctx_valido(), false) OR public.app_ctx_tenant_id() IS NULL OR public.app_ctx_usuario_id() IS NULL THEN
                    RAISE EXCEPTION 'Sin contexto firmado con Tenant y usuario: no se lee nada de otro Tenant.' USING ERRCODE = '42501';
                END IF;
                v_tec := public.app_ctx_tenant_id();
                RETURN QUERY
                    SELECT c."Id", c."TenantId",
                           (SELECT CASE WHEN pg_catalog.count(*) = 1 THEN pg_catalog.max(e."RazonSocial")::text END
                              FROM public."Empresas" e
                             WHERE e."TenantId" = c."TenantId" AND e."EsPropia" AND NOT e."EstaEliminado"),
                           c."CentroId", ce."Nombre"::text, c."Estado"::text, c."FechaInicio", c."FechaFin", c."FechaCierreReal"
                      FROM public."ContratosAcceso" c
                      LEFT JOIN public."Centros" ce ON ce."TenantId" = c."TenantId" AND ce."Id" = c."CentroId"
                     WHERE c."TenantContratistaId" = v_tec
                       AND c."TenantId" <> v_tec
                       AND NOT c."EstaEliminado"
                       AND EXISTS (SELECT 1 FROM public."ProductosContratados" pc
                                    WHERE pc."TenantId" = c."TenantId" AND pc."Linea" = 'Inbound'
                                      AND pc."Estado" = 'Vigente' AND NOT pc."EstaEliminado"
                                      AND pc."VigenteDesdeUtc" <= pg_catalog.clock_timestamp())
                     ORDER BY c."TenantId", c."FechaInicio", c."Id";
            END;
            $$;
            REVOKE ALL ON FUNCTION public.app_inbound_tec_contratos_vinculados() FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;
            GRANT EXECUTE ON FUNCTION public.app_inbound_tec_contratos_vinculados() TO cae_app_runtime;

            CREATE FUNCTION public.app_inbound_tec_decidir_contrato(p_contrato uuid, p_aceptar boolean)
                RETURNS text
                LANGUAGE plpgsql VOLATILE SECURITY DEFINER
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
            DECLARE
                v_tec uuid;
                v_estado text;
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles
                                WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                    RAISE EXCEPTION 'El rol % no evita la RLS: la lectura Inbound no puede comprobar los datos del Tenant propietario', current_user;
                END IF;
                IF NOT COALESCE(public.app_ctx_valido(), false) OR public.app_ctx_tenant_id() IS NULL OR public.app_ctx_usuario_id() IS NULL THEN
                    RAISE EXCEPTION 'Sin contexto firmado con Tenant y usuario: no se lee nada de otro Tenant.' USING ERRCODE = '42501';
                END IF;
                v_tec := public.app_ctx_tenant_id();
                IF NOT COALESCE(public.app_es_administrador_del_tenant(public.app_ctx_usuario_id(), v_tec), false) THEN
                    RAISE EXCEPTION 'Solo un Administrador del Tenant TEC decide un contrato de acceso.' USING ERRCODE = '42501';
                END IF;
                IF p_aceptar IS NULL THEN
                    RETURN NULL;
                END IF;
                UPDATE public."ContratosAcceso" c
                   SET "Estado" = CASE WHEN p_aceptar THEN 'Activo' ELSE 'Rechazado' END,
                       "Version" = public.app_inbound_nuevo_id()
                 WHERE c."Id" = p_contrato
                   AND c."TenantContratistaId" = v_tec
                   AND c."TenantId" <> v_tec
                   AND NOT c."EstaEliminado"
                   AND c."Estado" = 'PendienteDeConfirmar'
                   AND EXISTS (SELECT 1 FROM public."ProductosContratados" pc
                                WHERE pc."TenantId" = c."TenantId" AND pc."Linea" = 'Inbound'
                                  AND pc."Estado" = 'Vigente' AND NOT pc."EstaEliminado"
                                  AND pc."VigenteDesdeUtc" <= pg_catalog.clock_timestamp())
                RETURNING c."Estado" INTO v_estado;
                RETURN v_estado;
            END;
            $$;

            CREATE FUNCTION public.contrato_acceso_rechazo_final() RETURNS trigger
                LANGUAGE plpgsql
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
            BEGIN
                IF NEW."Id" IS DISTINCT FROM OLD."Id" THEN
                    RAISE EXCEPTION 'El identificador del contrato de acceso % no cambia: las asignaciones de Trabajadores del Tenant TEC lo nombran.', OLD."Id"
                        USING ERRCODE = 'check_violation';
                END IF;
                IF OLD."Estado" = 'Rechazado' AND NEW."Estado" IS DISTINCT FROM OLD."Estado" THEN
                    RAISE EXCEPTION 'El contrato de acceso % está rechazado por el Tenant TEC: el rechazo es final y su estado ya no cambia.', OLD."Id"
                        USING ERRCODE = 'check_violation';
                END IF;
                RETURN NEW;
            END;
            $$;
            CREATE TRIGGER "TR_ContratosAcceso_RechazoFinal" BEFORE UPDATE ON public."ContratosAcceso" FOR EACH ROW EXECUTE FUNCTION public.contrato_acceso_rechazo_final();
            REVOKE ALL ON FUNCTION public.app_inbound_tec_decidir_contrato(uuid, boolean) FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;
            GRANT EXECUTE ON FUNCTION public.app_inbound_tec_decidir_contrato(uuid, boolean) TO cae_app_runtime;
            """.ReplaceLineEndings("\n");

        // El Down no borra trazas: si alguna lectura ya quedó amparada por un consentimiento, se niega (precedente:
        // ProtegeLecturaIaInicialSalud). El candado impide que entre una entre la comprobación y el cambio de columnas. Las
        // dos tablas tienen RLS forzada: un propietario que no la evite vería los dos EXISTS vacíos, así que antes se exige
        // un rol que la evite.
        public static readonly string NegarDownConTrazasDeConsentimiento =
            """
            LOCK TABLE public."AccesosLecturaInbound" IN SHARE ROW EXCLUSIVE MODE;
            LOCK TABLE public."AsignacionesTrabajadorContratoAcceso" IN SHARE ROW EXCLUSIVE MODE;
            DO $migracion$
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles
                                WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                    RAISE EXCEPTION 'AnadeAsignacionYCorteLecturaInbound no se revierte con el rol %: no evita la RLS y no vería las trazas ni las asignaciones que revertir borraría.', current_user;
                END IF;
                IF EXISTS (SELECT 1 FROM public."AccesosLecturaInbound" WHERE "ConsentimientoId" IS NOT NULL) THEN
                    RAISE EXCEPTION 'AnadeAsignacionYCorteLecturaInbound no se revierte: hay lecturas amparadas por un consentimiento, y revertir borraría su traza.';
                END IF;
                IF EXISTS (SELECT 1 FROM public."AsignacionesTrabajadorContratoAcceso") THEN
                    RAISE EXCEPTION 'AnadeAsignacionYCorteLecturaInbound no se revierte: hay Trabajadores asignados a contratos de acceso, y revertir borraría esas decisiones del Tenant TEC.';
                END IF;
            END
            $migracion$;
            """.ReplaceLineEndings("\n");

        // Los cuerpos vigentes exactos antes de esta migración: autorizacion_del_contrato y archivo_autorizado tal como los
        // dejaron AnadeLecturaInboundEntreTenants y AnadeEvidenciasInbound más la guardia que FalloCerradoLecturaInbound les
        // insertó en el catálogo, y documentos_autorizados tal como lo dejó MarcaInboundSubidoPorQuienLee.
        public static readonly string RestauraLecturaM1 =
            """
            DROP TRIGGER "TR_ContratosAcceso_RechazoFinal" ON public."ContratosAcceso";
            DROP FUNCTION public.contrato_acceso_rechazo_final();
            DROP FUNCTION public.app_inbound_tec_decidir_contrato(uuid, boolean);
            DROP FUNCTION public.app_inbound_tec_contratos_vinculados();

            CREATE OR REPLACE FUNCTION public.app_inbound_autorizacion_del_contrato(p_contrato uuid)
                RETURNS TABLE("AutorizacionId" uuid, "VigenciaDesde" date, "VigenciaHasta" date, "Revocada" boolean,
                              "VigenteHoy" boolean, "IncluyeDocumentosEmpresa" boolean, "Trabajadores" integer)
                LANGUAGE plpgsql SECURITY DEFINER
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
            #variable_conflict use_column
            DECLARE
                v_lector uuid;
                v_tenant_contratista uuid;
                v_hoy date;
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles
                                WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                    RAISE EXCEPTION 'El rol % no evita la RLS: la lectura Inbound no puede comprobar los datos del Tenant propietario', current_user;
                END IF;
                IF NOT COALESCE(public.app_ctx_valido(), false) OR public.app_ctx_tenant_id() IS NULL OR public.app_ctx_usuario_id() IS NULL THEN
                    RAISE EXCEPTION 'Sin contexto firmado con Tenant y usuario: no se lee nada de otro Tenant.' USING ERRCODE = '42501';
                END IF;
                v_lector := public.app_ctx_tenant_id();
                v_hoy := (pg_catalog.now() AT TIME ZONE 'Europe/Madrid')::date;
                v_tenant_contratista := public.app_inbound_tenant_contratista_del_contrato(v_lector, p_contrato, v_hoy);
                IF v_tenant_contratista IS NULL THEN
                    RETURN;
                END IF;
                RETURN QUERY
                    SELECT a."Id", a."VigenciaDesde", a."VigenciaHasta", a."RevocadaEnUtc" IS NOT NULL,
                           EXISTS (SELECT 1 FROM public.app_inbound_autorizacion_aplicable(v_lector, p_contrato, v_hoy) ap
                                    WHERE ap.autorizacion_id = a."Id"),
                           a."IncluyeDocumentosEmpresa",
                           (SELECT pg_catalog.count(*)::integer FROM public."AutorizacionesLecturaTrabajadores" h
                              JOIN public."Trabajadores" t ON t."TenantId" = h."TenantId" AND t."Id" = h."TrabajadorId"
                             WHERE h."TenantId" = a."TenantId" AND h."AutorizacionId" = a."Id"
                               AND NOT t."EstaEliminado" AND t."AnonimizadoEnUtc" IS NULL)
                      FROM public."AutorizacionesLecturaDocumental" a
                     WHERE a."TenantId" = v_tenant_contratista
                       AND a."TenantDestinatarioId" = v_lector
                       AND a."ContratoAccesoId" = p_contrato
                     ORDER BY (a."RevocadaEnUtc" IS NULL) DESC, a."ConcedidaEnUtc" DESC
                     LIMIT 1;
            END;
            $$;

            CREATE OR REPLACE FUNCTION public.app_inbound_documentos_autorizados(p_contrato uuid)
                RETURNS TABLE("DocumentoId" uuid, "TrabajadorId" uuid, "TrabajadorNombre" text, "TrabajadorApellidos" text,
                              "TrabajadorDni" text, "TipoDocumentoNombre" text, "FechaEmision" date, "FechaVencimiento" date,
                              "EstadoVigencia" integer, "SoloConclusionAptitud" boolean, "SubidoPorQuienLee" boolean)
                LANGUAGE plpgsql SECURITY DEFINER
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
            #variable_conflict use_column
            DECLARE
                v_lector uuid;
                v_usuario uuid;
                v_aut record;
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles
                                WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                    RAISE EXCEPTION 'El rol % no evita la RLS: la lectura Inbound no puede comprobar los datos del Tenant propietario', current_user;
                END IF;
                IF NOT COALESCE(public.app_ctx_valido(), false) OR public.app_ctx_tenant_id() IS NULL OR public.app_ctx_usuario_id() IS NULL THEN
                    RAISE EXCEPTION 'Sin contexto firmado con Tenant y usuario: no se lee nada de otro Tenant.' USING ERRCODE = '42501';
                END IF;
                v_lector := public.app_ctx_tenant_id();
                v_usuario := public.app_ctx_usuario_id();
                SELECT * INTO v_aut FROM public.app_inbound_autorizacion_aplicable(
                    v_lector, p_contrato, (pg_catalog.now() AT TIME ZONE 'Europe/Madrid')::date);
                IF NOT FOUND THEN
                    RETURN;
                END IF;
                INSERT INTO public."AccesosLecturaInbound" ("Id", "TenantId", "AutorizacionId", "ContratoAccesoId", "TenantLectorId",
                                                            "TenantOrigenLectorId", "UsuarioId", "DocumentoId", "Tipo", "MomentoUtc")
                    VALUES (public.app_inbound_nuevo_id(), v_aut.tenant_contratista, v_aut.autorizacion_id, p_contrato, v_lector,
                            NULLIF(public.app_ctx_tenant_origen_id(), v_lector), v_usuario, NULL, 'Listado', pg_catalog.now());
                RETURN QUERY
                    SELECT d."Id", d."TrabajadorId", t."Nombre"::text, t."Apellidos"::text, t."Dni"::text, td."Nombre"::text,
                           d."FechaEmision", d."FechaVencimiento", d."EstadoVigencia", td."SoloConclusionAptitud",
                           COALESCE(d."SubidoPorUsuarioId" = v_usuario OR d."SubidoPorActorRealUsuarioId" = v_usuario, false)
                      FROM public."Documentos" d
                      JOIN public."TiposDocumento" td ON td."TenantId" = d."TenantId" AND td."Id" = d."TipoDocumentoId"
                      LEFT JOIN public."Trabajadores" t ON t."TenantId" = d."TenantId" AND t."Id" = d."TrabajadorId"
                     WHERE d."TenantId" = v_aut.tenant_contratista
                       AND d."Id" IN (SELECT public.app_inbound_documentos_del_alcance(
                                          v_aut.tenant_contratista, v_aut.autorizacion_id, v_aut.incluye_empresa))
                       AND EXISTS (SELECT 1 FROM public."AutorizacionesLecturaDocumental" a
                                    WHERE a."TenantId" = v_aut.tenant_contratista AND a."Id" = v_aut.autorizacion_id
                                      AND a."RevocadaEnUtc" IS NULL)
                     ORDER BY d."TrabajadorId" NULLS FIRST, td."Nombre", d."FechaEmision", d."Id";
            END;
            $$;

            CREATE OR REPLACE FUNCTION public.app_inbound_archivo_autorizado(p_contrato uuid, p_documento uuid)
                RETURNS TABLE("DocumentoId" uuid, "TenantPropietarioId" uuid, "ArchivoUrl" text, "SoloConclusionAptitud" boolean)
                LANGUAGE plpgsql SECURITY DEFINER
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
            #variable_conflict use_column
            DECLARE
                v_lector uuid;
                v_usuario uuid;
                v_aut record;
                v_archivo text;
                v_solo_conclusion boolean;
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles
                                WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                    RAISE EXCEPTION 'El rol % no evita la RLS: la lectura Inbound no puede comprobar los datos del Tenant propietario', current_user;
                END IF;
                IF NOT COALESCE(public.app_ctx_valido(), false) OR public.app_ctx_tenant_id() IS NULL OR public.app_ctx_usuario_id() IS NULL THEN
                    RAISE EXCEPTION 'Sin contexto firmado con Tenant y usuario: no se lee nada de otro Tenant.' USING ERRCODE = '42501';
                END IF;
                v_lector := public.app_ctx_tenant_id();
                v_usuario := public.app_ctx_usuario_id();
                SELECT * INTO v_aut FROM public.app_inbound_autorizacion_aplicable(
                    v_lector, p_contrato, (pg_catalog.now() AT TIME ZONE 'Europe/Madrid')::date);
                IF NOT FOUND THEN
                    RETURN;
                END IF;
                SELECT d."ArchivoUrl", td."SoloConclusionAptitud" INTO v_archivo, v_solo_conclusion
                  FROM public."Documentos" d
                  JOIN public."TiposDocumento" td ON td."TenantId" = d."TenantId" AND td."Id" = d."TipoDocumentoId"
                 WHERE d."TenantId" = v_aut.tenant_contratista
                   AND d."Id" = p_documento
                   AND d."Id" IN (SELECT public.app_inbound_documentos_del_alcance(
                                      v_aut.tenant_contratista, v_aut.autorizacion_id, v_aut.incluye_empresa))
                   AND EXISTS (SELECT 1 FROM public."AutorizacionesLecturaDocumental" a
                                WHERE a."TenantId" = v_aut.tenant_contratista AND a."Id" = v_aut.autorizacion_id
                                  AND a."RevocadaEnUtc" IS NULL);
                IF NOT FOUND THEN
                    RETURN;
                END IF;
                INSERT INTO public."AccesosLecturaInbound" ("Id", "TenantId", "AutorizacionId", "ContratoAccesoId", "TenantLectorId",
                                                            "TenantOrigenLectorId", "UsuarioId", "DocumentoId", "Tipo", "MomentoUtc")
                    VALUES (public.app_inbound_nuevo_id(), v_aut.tenant_contratista, v_aut.autorizacion_id, p_contrato, v_lector,
                            NULLIF(public.app_ctx_tenant_origen_id(), v_lector), v_usuario, p_documento, 'Apertura', pg_catalog.now());
                RETURN QUERY SELECT p_documento, v_aut.tenant_contratista, v_archivo, v_solo_conclusion;
            END;
            $$;

            DROP FUNCTION public.app_inbound_documentos_del_contrato(uuid, uuid, uuid, uuid);
            DROP FUNCTION public.app_inbound_lectura_del_contrato(uuid, uuid, date);
            """.ReplaceLineEndings("\n");

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<Guid>(
                name: "AutorizacionId",
                table: "AccesosLecturaInbound",
                type: "uuid",
                nullable: true,
                oldClrType: typeof(Guid),
                oldType: "uuid");

            migrationBuilder.AddColumn<Guid>(
                name: "ConsentimientoId",
                table: "AccesosLecturaInbound",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddUniqueConstraint(
                name: "AK_ConsentimientosLecturaDocumental_TenantId_Id",
                table: "ConsentimientosLecturaDocumental",
                columns: new[] { "TenantId", "Id" });

            migrationBuilder.CreateTable(
                name: "AsignacionesTrabajadorContratoAcceso",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantTceId = table.Column<Guid>(type: "uuid", nullable: false),
                    ContratoAccesoId = table.Column<Guid>(type: "uuid", nullable: false),
                    CentroId = table.Column<Guid>(type: "uuid", nullable: false),
                    TrabajadorId = table.Column<Guid>(type: "uuid", nullable: false),
                    AsignadaPorUsuarioId = table.Column<Guid>(type: "uuid", nullable: false),
                    AsignadaEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    RetiradaPorUsuarioId = table.Column<Guid>(type: "uuid", nullable: true),
                    RetiradaEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AsignacionesTrabajadorContratoAcceso", x => x.Id);
                    table.CheckConstraint("CK_AsignacionesTrabajadorContrato_RetiradaEntera", "(\"RetiradaEnUtc\" IS NULL) = (\"RetiradaPorUsuarioId\" IS NULL)");
                    table.CheckConstraint("CK_AsignacionesTrabajadorContrato_RetiradaNoAnterior", "\"RetiradaEnUtc\" IS NULL OR \"RetiradaEnUtc\" >= \"AsignadaEnUtc\"");
                    table.CheckConstraint("CK_AsignacionesTrabajadorContrato_TceAjeno", "\"TenantTceId\" <> \"TenantId\"");
                    table.ForeignKey(
                        name: "FK_AsignacionesTrabajadorContratoAcceso_Trabajadores_TenantId_~",
                        columns: x => new { x.TenantId, x.TrabajadorId },
                        principalTable: "Trabajadores",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_AccesosLecturaInbound_Consentimiento",
                table: "AccesosLecturaInbound",
                columns: new[] { "TenantId", "ConsentimientoId", "MomentoUtc" });

            migrationBuilder.AddCheckConstraint(
                name: "CK_AccesosLecturaInbound_UnAmparo",
                table: "AccesosLecturaInbound",
                sql: "num_nonnulls(\"AutorizacionId\", \"ConsentimientoId\") = 1");

            migrationBuilder.CreateIndex(
                name: "IX_AsignacionesTrabajadorContrato_Trabajador",
                table: "AsignacionesTrabajadorContratoAcceso",
                columns: new[] { "TenantId", "TrabajadorId" });

            migrationBuilder.CreateIndex(
                name: "IX_AsignacionesTrabajadorContrato_UnaVigente",
                table: "AsignacionesTrabajadorContratoAcceso",
                columns: new[] { "TenantId", "ContratoAccesoId", "TrabajadorId" },
                unique: true,
                filter: "\"RetiradaEnUtc\" IS NULL");

            migrationBuilder.AddForeignKey(
                name: "FK_AccesosLecturaInbound_ConsentimientosLecturaDocumental_Tena~",
                table: "AccesosLecturaInbound",
                columns: new[] { "TenantId", "ConsentimientoId" },
                principalTable: "ConsentimientosLecturaDocumental",
                principalColumns: new[] { "TenantId", "Id" },
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.Sql(TablaAsignaciones);
            migrationBuilder.Sql(CorteLectura);
            migrationBuilder.Sql(FuncionesTec);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(NegarDownConTrazasDeConsentimiento);
            migrationBuilder.Sql(RestauraLecturaM1);

            migrationBuilder.DropForeignKey(
                name: "FK_AccesosLecturaInbound_ConsentimientosLecturaDocumental_Tena~",
                table: "AccesosLecturaInbound");

            migrationBuilder.DropTable(
                name: "AsignacionesTrabajadorContratoAcceso");

            // El disparador cae con su tabla; su función, no.
            migrationBuilder.Sql("DROP FUNCTION public.asignacion_trabajador_contrato_inmutable();");

            migrationBuilder.DropUniqueConstraint(
                name: "AK_ConsentimientosLecturaDocumental_TenantId_Id",
                table: "ConsentimientosLecturaDocumental");

            migrationBuilder.DropIndex(
                name: "IX_AccesosLecturaInbound_Consentimiento",
                table: "AccesosLecturaInbound");

            migrationBuilder.DropCheckConstraint(
                name: "CK_AccesosLecturaInbound_UnAmparo",
                table: "AccesosLecturaInbound");

            migrationBuilder.DropColumn(
                name: "ConsentimientoId",
                table: "AccesosLecturaInbound");

            // Sin valor por defecto: antes no lo tenía, y la negación de arriba deja todas las filas con autorización.
            migrationBuilder.AlterColumn<Guid>(
                name: "AutorizacionId",
                table: "AccesosLecturaInbound",
                type: "uuid",
                nullable: false,
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);
        }
    }
}
