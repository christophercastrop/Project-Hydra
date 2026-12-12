using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>
    /// Dos reglas de negocio del contrato de acceso que hasta ahora solo vivían en la pantalla pasan a la base (decisiones de
    /// Chris del 2026-12-10, auditoría Inbound multi-Tenant):
    /// <list type="bullet">
    /// <item><b>R1-05, regla n.º 2.</b> <c>app_inbound_tec_decidir_contrato(p_contrato, p_aceptar)</c> no acepta un contrato
    /// Pendiente de confirmar si el par Tenant TEC–Tenant TCE tiene vigente un rechazo (<c>ConfirmacionesTenantTce</c> del
    /// Tenant TEC del contexto, <c>"Estado" = 'Rechazado'</c> y sin sustituir): devuelve NULL, como cuando no hay nada que
    /// decidir, y no cambia nada. Rechazar un contrato y aceptar con el par sin decidir o confirmado siguen igual.
    /// <c>DecidirTenantTceCommand</c> confirma el par antes de aceptar los que esperan, en la misma transacción, así que la
    /// función ya ve la confirmación nueva. Si otro Administrador rechaza el par a la vez, el resultado es el mismo que
    /// aceptar y después rechazar el par, que está permitido: rechazar el par no rechaza contratos.</item>
    /// <item><b>R3-02.</b> <c>app_inbound_vincular_contrato_por_cif(p_contrato, p_version)</c> no vincula un contrato
    /// cerrado. Con el contrato ya bloqueado (<c>FOR UPDATE</c>) y después de «ya vinculado» y de la Version, exige el mismo
    /// predicado que <c>ContratoAcceso.EstaAbierto</c>: sin cierre real y en Pendiente de confirmar, Activo o Suspendido. Un
    /// Cancelado o un Finalizado (también el Suspendido o el Activo con cierre real, cuyo estado efectivo es Finalizado)
    /// responde <c>SinCoincidencia</c> antes de tomar los candados del cotejo: no cuenta para los límites ni deja traza.
    /// <c>VincularTenantContratistaCommand</c> lo responde antes con su propio error; en la función solo llega si se salta la
    /// aplicación, porque cerrar el contrato renueva su Version y la carrera da <c>ConflictoVersion</c>. Para el resto de
    /// caminos, y para la ranura anterior durante el relevo, el disparador <see cref="VinculoSoloAbierto"/> rechaza en
    /// <c>ContratosAcceso</c> el vínculo de un contrato cerrado.</item>
    /// </list>
    /// </summary>
    /// <remarks>
    /// <c>CREATE OR REPLACE</c> con la misma firma, el mismo tipo de resultado y los mismos valores posibles: conserva
    /// <c>SECURITY DEFINER</c>, volatilidad, <c>search_path</c> fijo, propietario y privilegios, y se repiten igual el
    /// <c>REVOKE</c> y el <c>GRANT</c>. No toca columnas, políticas ni la RLS; añade un disparador sobre
    /// <c>ContratosAcceso</c>. Compatible con la ranura anterior, que llama a las mismas firmas y entiende las mismas
    /// respuestas; su atajo sobre un contrato cerrado recibe ahora un error de la base en lugar de vincular, que es lo que
    /// R3-02 pide. El Down quita el disparador y su función, y devuelve las dos funciones al texto exacto de
    /// <see cref="AnadeAsignacionYCorteLecturaInbound"/> y <see cref="AnadeVinculoContratoPorCifInbound"/>, que ninguna migración
    /// posterior redefine: se toma de esas mismas constantes, cambiando solo <c>CREATE</c> por <c>CREATE OR REPLACE</c>.
    /// </remarks>
    public partial class ExigeParNoRechazadoYContratoAbiertoInbound : Migration
    {
        private const string FirmaDecidir = "public.app_inbound_tec_decidir_contrato(";
        private const string FirmaVincular = "public.app_inbound_vincular_contrato_por_cif(";

        private const string PrivilegiosDecidir =
            """

            REVOKE ALL ON FUNCTION public.app_inbound_tec_decidir_contrato(uuid, boolean) FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;
            GRANT EXECUTE ON FUNCTION public.app_inbound_tec_decidir_contrato(uuid, boolean) TO cae_app_runtime;
            """;

        private const string PrivilegiosVincular =
            """

            REVOKE ALL ON FUNCTION public.app_inbound_vincular_contrato_por_cif(uuid, uuid) FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;
            GRANT EXECUTE ON FUNCTION public.app_inbound_vincular_contrato_por_cif(uuid, uuid) TO cae_app_runtime;
            """;

        public static readonly string DecidirContrato =
            """
            CREATE OR REPLACE FUNCTION public.app_inbound_tec_decidir_contrato(p_contrato uuid, p_aceptar boolean)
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
                   -- Regla n.º 2 (R1-05): con el par rechazado no se acepta un contrato suelto; antes se confirma el par.
                   AND (NOT p_aceptar
                        OR NOT EXISTS (SELECT 1 FROM public."ConfirmacionesTenantTce" cf
                                        WHERE cf."TenantId" = v_tec AND cf."TenantTceId" = c."TenantId"
                                          AND cf."Estado" = 'Rechazado' AND cf."SustituidaEnUtc" IS NULL))
                RETURNING c."Estado" INTO v_estado;
                RETURN v_estado;
            END;
            $$;
            """.ReplaceLineEndings("\n") + PrivilegiosDecidir.ReplaceLineEndings("\n");

        public static readonly string VincularContratoPorCif =
            $$"""
            CREATE OR REPLACE FUNCTION public.app_inbound_vincular_contrato_por_cif(p_contrato uuid, p_version uuid)
                RETURNS text
                LANGUAGE plpgsql VOLATILE SECURITY DEFINER
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
            DECLARE
                v_tce uuid;
                v_usuario uuid;
                v_ahora timestamp with time zone;
                v_empresa uuid;
                v_vinculado uuid;
                v_version uuid;
                v_estado text;
                v_cierre date;
                v_cif text;
                v_persona_fisica boolean;
                v_tec uuid;
                v_encontrado boolean;
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles
                                WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                    RAISE EXCEPTION 'El rol % no evita la RLS: el vínculo por CIF no puede ver el CIF de otro Tenant propietario', current_user;
                END IF;
                IF NOT COALESCE(public.app_ctx_valido(), false) OR public.app_ctx_tenant_id() IS NULL OR public.app_ctx_usuario_id() IS NULL THEN
                    RAISE EXCEPTION 'Sin contexto firmado con Tenant y usuario: no se vincula ningún contrato.' USING ERRCODE = '42501';
                END IF;
                v_tce := public.app_ctx_tenant_id();
                v_usuario := public.app_ctx_usuario_id();
                IF NOT EXISTS (SELECT 1 FROM public."ProductosContratados" pc
                                WHERE pc."TenantId" = v_tce AND pc."Linea" = 'Inbound'
                                  AND pc."Estado" = 'Vigente' AND NOT pc."EstaEliminado"
                                  AND pc."VigenteDesdeUtc" <= pg_catalog.clock_timestamp()) THEN
                    RAISE EXCEPTION 'El Tenant del contexto no tiene la línea Inbound vigente: no vincula contratos por CIF.' USING ERRCODE = '42501';
                END IF;
                IF pg_catalog.current_setting('transaction_isolation') <> 'read committed' THEN
                    RAISE EXCEPTION 'El vínculo por CIF solo se ejecuta en READ COMMITTED: con otra instantánea el límite no se cumple.' USING ERRCODE = '25000';
                END IF;

                -- Solo un contrato del Tenant del contexto: el filtro explícito sustituye a la RLS que este propietario evita.
                SELECT c."EmpresaContratistaId", c."TenantContratistaId", c."Version", c."Estado"::text, c."FechaCierreReal"
                  INTO v_empresa, v_vinculado, v_version, v_estado, v_cierre
                  FROM public."ContratosAcceso" c
                 WHERE c."Id" = p_contrato AND c."TenantId" = v_tce AND NOT c."EstaEliminado"
                   FOR UPDATE;
                IF NOT FOUND THEN
                    RETURN 'SinCoincidencia';
                END IF;
                IF v_vinculado IS NOT NULL THEN
                    RETURN 'YaVinculado';
                END IF;
                IF p_version IS NULL OR v_version IS DISTINCT FROM p_version THEN
                    RETURN 'ConflictoVersion';
                END IF;
                -- R3-02: un contrato cerrado no se vincula por CIF. El predicado de ContratoAcceso.EstaAbierto, con la fila
                -- bloqueada; antes de los candados del cotejo, así que ni cuenta ni deja traza.
                IF v_cierre IS NOT NULL OR v_estado IS NULL OR v_estado NOT IN ('PendienteDeConfirmar', 'Activo', 'Suspendido') THEN
                    RETURN 'SinCoincidencia';
                END IF;

                -- El CIF es el de la Empresa contratista del contrato, ya normalizado por Empresa.FijarCif.
                SELECT e."Cif"::text INTO v_cif
                  FROM public."Empresas" e
                 WHERE e."Id" = v_empresa AND e."TenantId" = v_tce AND NOT e."EstaEliminado";
                IF v_cif IS NULL OR v_cif !~ '^([ABCDEFGHJNPQRSUVW][0123456789]{7}[0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ]|[0123456789]{8}[ABCDEFGHIJKLMNOPQRSTUVWXYZ]|[XYZ][0123456789]{7}[ABCDEFGHIJKLMNOPQRSTUVWXYZ])$' THEN
                    RETURN 'SinCoincidencia';
                END IF;
                v_persona_fisica := v_cif !~ '^[ABCDEFGHJNPQRSUVW]';

                -- Las mismas claves y el mismo orden que el cotejo: los dos comparten los límites.
                PERFORM pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtextextended('app_inbound_empresa_por_cif:usuario:' || v_usuario::text, 0));
                PERFORM pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtextextended('app_inbound_empresa_por_cif:tenant:' || v_tce::text, 0));
                v_ahora := pg_catalog.clock_timestamp();
                IF (SELECT pg_catalog.count(*) FROM public."ConsultasCifInbound" q
                     WHERE q."Papel" = 'Consultante' AND q."UsuarioConsultanteId" = v_usuario
                       AND q."OcurridoEnUtc" > v_ahora - interval '1 hour') >= {{AnadeCotejoCifInbound.LimiteCotejosPorUsuarioHora}}
                   OR (SELECT pg_catalog.count(*) FROM public."ConsultasCifInbound" q
                        WHERE q."TenantId" = v_tce AND q."Papel" = 'Consultante'
                          AND q."OcurridoEnUtc" > v_ahora - interval '24 hours') >= {{AnadeCotejoCifInbound.LimiteCotejosPorTenantDia}} THEN
                    RAISE EXCEPTION 'Límite de cotejos de CIF superado: vuelve a intentarlo más tarde.' USING ERRCODE = '54000';
                END IF;

                -- CifsPropietarioTenant."Cif" es único: a lo sumo un Tenant; si cuenta lo decide la regla común de elegibilidad.
                IF NOT v_persona_fisica THEN
                    SELECT c."TenantId" INTO v_tec
                      FROM public."CifsPropietarioTenant" c
                     WHERE c."Cif" = v_cif;
                END IF;
                v_encontrado := NOT v_persona_fisica AND v_tec IS NOT NULL
                                AND public.app_inbound_tenant_tec_elegible(v_tec, v_tce);

                INSERT INTO public."ConsultasCifInbound"
                       ("Id", "TenantId", "TenantConsultanteId", "UsuarioConsultanteId", "Cif", "Papel", "Encontrado", "OcurridoEnUtc")
                VALUES (public.app_inbound_nuevo_id(), v_tce, v_tce, v_usuario, v_cif, 'Consultante', v_encontrado, v_ahora);
                IF NOT v_encontrado THEN
                    RETURN 'SinCoincidencia';
                END IF;
                INSERT INTO public."ConsultasCifInbound"
                       ("Id", "TenantId", "TenantConsultanteId", "UsuarioConsultanteId", "Cif", "Papel", "Encontrado", "OcurridoEnUtc")
                VALUES (public.app_inbound_nuevo_id(), v_tec, v_tce, NULL, v_cif, 'Consultado', true, v_ahora);

                UPDATE public."ContratosAcceso" c
                   SET "TenantContratistaId" = v_tec, "Version" = public.app_inbound_nuevo_id()
                 WHERE c."Id" = p_contrato AND c."TenantId" = v_tce AND c."TenantContratistaId" IS NULL AND c."Version" = p_version;
                RETURN 'Vinculado';
            END;
            $$;
            """.ReplaceLineEndings("\n") + PrivilegiosVincular.ReplaceLineEndings("\n");

        /// <summary>El texto anterior de <c>app_inbound_tec_decidir_contrato</c>, tal como lo creó su migración.</summary>
        public static string DecidirContratoAnterior { get; } =
            ComoReemplazo(AnadeAsignacionYCorteLecturaInbound.FuncionesTec, FirmaDecidir) + PrivilegiosDecidir.ReplaceLineEndings("\n");

        /// <summary>El texto anterior de <c>app_inbound_vincular_contrato_por_cif</c>, tal como lo creó su migración.</summary>
        public static string VincularContratoPorCifAnterior { get; } =
            ComoReemplazo(AnadeVinculoContratoPorCifInbound.CreaFuncionVincularContratoPorCif, FirmaVincular) + PrivilegiosVincular.ReplaceLineEndings("\n");

        /// <summary>
        /// Recorta de <paramref name="migracion"/> la definición de la función que empieza por <c>CREATE FUNCTION</c> +
        /// <paramref name="firma"/> hasta su <c>$$;</c>, y la convierte en <c>CREATE OR REPLACE FUNCTION</c>. El cuerpo no se
        /// toca: es el mismo texto que se aplicó.
        /// </summary>
        private static string ComoReemplazo(string migracion, string firma)
        {
            const string Crear = "CREATE FUNCTION ";
            const string Fin = "$$;";
            var desde = migracion.IndexOf(Crear + firma, StringComparison.Ordinal);
            var hasta = desde < 0 ? -1 : migracion.IndexOf(Fin, desde, StringComparison.Ordinal);
            if (desde < 0 || hasta < 0 || migracion.IndexOf(Crear + firma, desde + 1, StringComparison.Ordinal) >= 0)
                throw new InvalidOperationException($"No se encuentra una sola definición de {firma} en la migración de origen.");
            return "CREATE OR REPLACE FUNCTION " + migracion[(desde + Crear.Length)..(hasta + Fin.Length)];
        }

        /// <summary>
        /// R3-02 en la base, para todos los caminos y las dos ranuras (ronda 1 de Codex): el atajo «vincular como en el
        /// contrato» escribe el vínculo por EF, y el binario de la ranura anterior no tiene la guarda <c>EstaAbierto</c> de
        /// <c>VincularComoEnContratoCommand</c>. <c>TR_ContratosAcceso_VinculoSoloAbierto</c> rechaza, para cualquier rol, que
        /// <c>TenantContratistaId</c> pase a un valor nuevo si el contrato, antes o después de la fila, no está abierto: el mismo
        /// predicado que la función por CIF y que <c>ContratoAcceso.EstaAbierto</c> (sin cierre real y en Pendiente de
        /// confirmar, Activo o Suspendido). Solo <c>UPDATE</c>: el alta (<c>CrearContratoAccesoCommand</c>) crea sin vínculo y
        /// las siembras vinculan al crear, antes de cerrar. Cerrar no toca <c>TenantContratistaId</c>, y nada lo vacía
        /// (<c>TR_ContratosAcceso_TenantContratistaUnaVez</c>), así que no hay desvínculo que permitir.
        /// </summary>
        public static readonly string VinculoSoloAbierto =
            """
            CREATE FUNCTION public.contrato_acceso_vinculo_solo_abierto() RETURNS trigger
                LANGUAGE plpgsql
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
            BEGIN
                RAISE EXCEPTION 'El contrato de acceso % está cerrado: no se vincula con el Tenant de la Empresa contratista (R3-02).', OLD."Id"
                    USING ERRCODE = 'check_violation', CONSTRAINT = 'TR_ContratosAcceso_VinculoSoloAbierto';
            END;
            $$;

            CREATE TRIGGER "TR_ContratosAcceso_VinculoSoloAbierto"
                BEFORE UPDATE OF "TenantContratistaId" ON public."ContratosAcceso"
                FOR EACH ROW
                WHEN (NEW."TenantContratistaId" IS NOT NULL
                      AND NEW."TenantContratistaId" IS DISTINCT FROM OLD."TenantContratistaId"
                      AND (OLD."FechaCierreReal" IS NOT NULL OR OLD."Estado" NOT IN ('PendienteDeConfirmar', 'Activo', 'Suspendido')
                           OR NEW."FechaCierreReal" IS NOT NULL OR NEW."Estado" NOT IN ('PendienteDeConfirmar', 'Activo', 'Suspendido')))
                EXECUTE FUNCTION public.contrato_acceso_vinculo_solo_abierto();
            """.ReplaceLineEndings("\n");

        /// <summary>El Down del disparador: el esquema vuelve a no tenerlo.</summary>
        public static readonly string QuitaVinculoSoloAbierto =
            """
            DROP TRIGGER "TR_ContratosAcceso_VinculoSoloAbierto" ON public."ContratosAcceso";
            DROP FUNCTION public.contrato_acceso_vinculo_solo_abierto();
            """.ReplaceLineEndings("\n");

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(DecidirContrato);
            migrationBuilder.Sql(VincularContratoPorCif);
            migrationBuilder.Sql(VinculoSoloAbierto);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(QuitaVinculoSoloAbierto);
            migrationBuilder.Sql(DecidirContratoAnterior);
            migrationBuilder.Sql(VincularContratoPorCifAnterior);
        }
    }
}
