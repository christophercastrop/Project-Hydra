using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>
    /// Asignaciones confirmables (DECISION_LOG 2026-12-05), PR 2: el Tenant TCE confirma o rechaza la asignación de un
    /// Trabajador del Tenant TEC a uno de sus contratos de acceso, y el Tenant TEC lee el cupo de Trabajadores de ese contrato.
    /// Dos funciones nuevas con el contrato de las vecinas <c>app_inbound_*</c>: plpgsql <c>SECURITY DEFINER</c> con el
    /// propietario de las migraciones, <c>search_path</c> fijo, falla cerrada si el propietario no evita la RLS, 42501 sin
    /// contexto firmado, y <c>EXECUTE</c> solo para <c>cae_app_runtime</c>. Aditiva: la ranura anterior no las conoce y no se
    /// toca ninguna función existente (tampoco <c>app_inbound_tec_contratos_vinculados</c>, cuyo retorno usa la ranura anterior).
    /// <para>
    /// <b><c>app_inbound_tce_decidir_asignacion(p_contrato, p_asignacion, p_confirmar, p_superar_cupo)</c>.</b> La asignación es
    /// una fila del Tenant TEC y la RLS la oculta, como debe, a la conexión del Tenant TCE. Autoridad que va aquí (D3): el
    /// Tenant TCE sale del contexto firmado, nunca de un parámetro; su línea Inbound vigente (42501 si no); el contrato es del
    /// Tenant TCE del contexto, no eliminado y vinculado; la asignación es de ese contrato, de su Centro actual, del Tenant TEC
    /// con el que está vinculado y nombra a este Tenant TCE. Si algo de eso falla responde <c>NoEncontrada</c>, igual que un Id
    /// que no existe. Antes de llamar, <c>DecidirAsignacionTrabajadorCommand</c> comprueba <c>GestionarInbound</c>, el lado de
    /// gestión, la ausencia de impersonación y el ámbito efectivo sobre el Cliente empresarial del contrato. La base no conoce
    /// el ámbito efectivo del actor y solo la aplicación lo comprueba. Por eso la función recibe el contrato además de la
    /// asignación y exige que esta pertenezca al contrato comprobado. Así se impide decidir una asignación de otro contrato
    /// indicando uno visible. Con papel Inbound en una petición Inbound (Q25), el Gestor CAE y el Coordinador CAE
    /// externos alcanzan el Tenant TCE entero mientras la Asignación de Operación Inbound de su Operador CAE siga autorizando,
    /// incluso sin Asignación de Cartera. La cartera Inbound determina la cola por defecto sin limitar el ámbito efectivo.
    /// </para>
    /// <para>
    /// <b>Cupo (D4).</b> <c>ContratosAcceso."CupoTrabajadores"</c> cuenta solo las asignaciones Confirmadas, vigentes, del
    /// Centro actual y de Trabajadores no eliminados ni anonimizados, el mismo criterio que el recuento de
    /// <c>app_inbound_autorizacion_del_contrato</c>; NULL es sin límite. Confirmar la que lo supera no escribe y responde
    /// <c>SuperaCupo</c>, salvo con <c>p_superar_cupo</c>, que confirma y responde <c>ConfirmadaSuperandoCupo</c> para que la
    /// auditoría lo diga: avisa y exige confirmación explícita, no bloquea. El contrato se bloquea con FOR NO KEY UPDATE antes de
    /// contar, así que dos confirmaciones del mismo contrato se esperan y la segunda cuenta la primera; y solo corre en READ
    /// COMMITTED (25000 si no), porque con una instantánea de transacción la segunda contaría sin la primera.
    /// </para>
    /// <para>
    /// <b>Transiciones.</b> Pendiente → Confirmada o Rechazada, y Confirmada → Rechazada (rechazar después de confirmar, que
    /// la PR 1 dejó abierto para esta: se permite, y quita la lectura C4 en el acto). Rechazada → Confirmada no: responde
    /// <c>YaRechazada</c> sin escribir (además lo impide <c>asignacion_trabajador_contrato_inmutable</c>). Pedir el estado
    /// que ya tiene responde <c>SinCambios</c> sin escribir ni fechar de nuevo (idempotente). Una retirada no se decide:
    /// <c>Retirada</c>. Escribe <c>Estado</c> y <c>DecididaEnUtc</c> (con <c>clock_timestamp()</c>); quién del Tenant TCE
    /// decidió no se guarda en la fila del Tenant TEC (P-4): va a la auditoría del Tenant TCE, que escribe la aplicación en la
    /// misma transacción. El rechazo no lleva motivo en la v1 (D2). <c>p_confirmar</c> NULL es un error (22004): ninguna
    /// petición incompleta decide.
    /// </para>
    /// <para>
    /// <b><c>app_inbound_tec_cupo_contrato(p_contrato)</c>.</b> Para el Tenant TEC del contexto, de un contrato vinculado con
    /// él (no eliminado, de otro Tenant, con la línea Inbound del Tenant TCE vigente, como
    /// <c>app_inbound_tec_contratos_vinculados</c>): el cupo y cuántas de sus asignaciones lo ocupan, con el mismo criterio.
    /// Ninguna fila si no. Hoy la base solo admite un Tenant TEC por contrato (la participación solo recibe el del contrato),
    /// así que el recuento es el del contrato entero y no revela nada de otro Tenant TEC. Si un contrato llegara a admitir
    /// varios, las dos funciones cuentan solo las del Tenant TEC vinculado y habría que decidir el cupo compartido (IN-44).
    /// </para>
    /// </summary>
    public partial class AnadeDecisionAsignacionesTce : Migration
    {
        /// <summary>El criterio del recuento del cupo, el mismo en las dos funciones. Usa <c>a</c> y <c>t</c>.</summary>
        private const string OcupanCupo =
            """
            a."RetiradaEnUtc" IS NULL AND a."Estado" = 'Confirmada'
                               AND NOT t."EstaEliminado" AND t."AnonimizadoEnUtc" IS NULL
            """;

        public static string CreaFuncionDecidirAsignacion { get; } =
            $$"""
            CREATE FUNCTION public.app_inbound_tce_decidir_asignacion(p_contrato uuid, p_asignacion uuid, p_confirmar boolean, p_superar_cupo boolean)
                RETURNS text
                LANGUAGE plpgsql VOLATILE SECURITY DEFINER
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
            DECLARE
                v_tce uuid;
                v_tec uuid;
                v_centro uuid;
                v_cupo integer;
                v_estado text;
                v_retirada timestamp with time zone;
                v_confirmadas integer;
                v_supera boolean := false;
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles
                                WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                    RAISE EXCEPTION 'El rol % no evita la RLS: la decisión del Tenant TCE no puede ver la asignación del Tenant TEC, Tenant propietario de la fila', current_user;
                END IF;
                IF NOT COALESCE(public.app_ctx_valido(), false) OR public.app_ctx_tenant_id() IS NULL OR public.app_ctx_usuario_id() IS NULL THEN
                    RAISE EXCEPTION 'Sin contexto firmado con Tenant y usuario: no se decide ninguna asignación.' USING ERRCODE = '42501';
                END IF;
                v_tce := public.app_ctx_tenant_id();
                IF NOT EXISTS (SELECT 1 FROM public."ProductosContratados" pc
                                WHERE pc."TenantId" = v_tce AND pc."Linea" = 'Inbound'
                                  AND pc."Estado" = 'Vigente' AND NOT pc."EstaEliminado"
                                  AND pc."VigenteDesdeUtc" <= pg_catalog.clock_timestamp()) THEN
                    RAISE EXCEPTION 'El Tenant del contexto no tiene la línea Inbound vigente: no decide asignaciones.' USING ERRCODE = '42501';
                END IF;
                IF pg_catalog.current_setting('transaction_isolation') <> 'read committed' THEN
                    RAISE EXCEPTION 'La decisión de una asignación solo se ejecuta en READ COMMITTED: con otra instantánea el cupo no se cumple.' USING ERRCODE = '25000';
                END IF;
                IF p_confirmar IS NULL THEN
                    RAISE EXCEPTION 'Falta la decisión: confirmar o rechazar.' USING ERRCODE = '22004';
                END IF;

                -- Solo un contrato del Tenant del contexto: el filtro explícito sustituye a la RLS que este propietario evita. El
                -- bloqueo serializa las decisiones del mismo contrato para el recuento del cupo; NO KEY porque no hace falta
                -- más: no choca con el FOR KEY SHARE de las claves foráneas que lo nombran (dar de alta una asignación del
                -- contrato no espera a una decisión) y sí con otra decisión del mismo contrato.
                SELECT c."TenantContratistaId", c."CentroId", c."CupoTrabajadores"
                  INTO v_tec, v_centro, v_cupo
                  FROM public."ContratosAcceso" c
                 WHERE c."Id" = p_contrato AND c."TenantId" = v_tce AND NOT c."EstaEliminado"
                   FOR NO KEY UPDATE;
                IF NOT FOUND OR v_tec IS NULL OR v_tec = v_tce THEN
                    RETURN 'NoEncontrada';
                END IF;

                SELECT a."Estado"::text, a."RetiradaEnUtc"
                  INTO v_estado, v_retirada
                  FROM public."AsignacionesTrabajadorContratoAcceso" a
                 WHERE a."Id" = p_asignacion AND a."TenantId" = v_tec AND a."TenantTceId" = v_tce
                   AND a."ContratoAccesoId" = p_contrato AND a."CentroId" = v_centro
                   FOR UPDATE;
                IF NOT FOUND THEN
                    RETURN 'NoEncontrada';
                END IF;
                IF v_retirada IS NOT NULL THEN
                    RETURN 'Retirada';
                END IF;
                -- Entre paréntesis: PL/pgSQL corta la condición de un IF en el primer THEN fuera de paréntesis, y el del
                -- CASE la dejaría a medias (42601 al crear la función).
                IF v_estado = (CASE WHEN p_confirmar THEN 'Confirmada' ELSE 'Rechazada' END) THEN
                    RETURN 'SinCambios';
                END IF;
                IF p_confirmar AND v_estado = 'Rechazada' THEN
                    RETURN 'YaRechazada';
                END IF;

                IF p_confirmar AND v_cupo IS NOT NULL THEN
                    SELECT pg_catalog.count(*)::integer INTO v_confirmadas
                      FROM public."AsignacionesTrabajadorContratoAcceso" a
                      JOIN public."Trabajadores" t ON t."TenantId" = a."TenantId" AND t."Id" = a."TrabajadorId"
                     WHERE a."TenantId" = v_tec AND a."TenantTceId" = v_tce
                       AND a."ContratoAccesoId" = p_contrato AND a."CentroId" = v_centro
                       AND {{OcupanCupo}};
                    v_supera := v_confirmadas >= v_cupo;
                    IF v_supera AND NOT COALESCE(p_superar_cupo, false) THEN
                        RETURN 'SuperaCupo';
                    END IF;
                END IF;

                UPDATE public."AsignacionesTrabajadorContratoAcceso" a
                   SET "Estado" = CASE WHEN p_confirmar THEN 'Confirmada' ELSE 'Rechazada' END,
                       "DecididaEnUtc" = pg_catalog.clock_timestamp()
                 WHERE a."Id" = p_asignacion AND a."TenantId" = v_tec;
                RETURN CASE
                    WHEN p_confirmar AND v_supera THEN 'ConfirmadaSuperandoCupo'
                    WHEN p_confirmar THEN 'Confirmada'
                    WHEN v_estado = 'Confirmada' THEN 'RechazadaTrasConfirmar'
                    ELSE 'Rechazada'
                END;
            END;
            $$;
            REVOKE ALL ON FUNCTION public.app_inbound_tce_decidir_asignacion(uuid, uuid, boolean, boolean) FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;
            GRANT EXECUTE ON FUNCTION public.app_inbound_tce_decidir_asignacion(uuid, uuid, boolean, boolean) TO cae_app_runtime;
            """;

        public static string CreaFuncionCupoContratoTec { get; } =
            $$"""
            CREATE FUNCTION public.app_inbound_tec_cupo_contrato(p_contrato uuid)
                RETURNS TABLE("CupoTrabajadores" integer, "Confirmadas" integer)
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
                    SELECT c."CupoTrabajadores",
                           (SELECT pg_catalog.count(*)::integer
                              FROM public."AsignacionesTrabajadorContratoAcceso" a
                              JOIN public."Trabajadores" t ON t."TenantId" = a."TenantId" AND t."Id" = a."TrabajadorId"
                             WHERE a."TenantId" = v_tec AND a."TenantTceId" = c."TenantId"
                               AND a."ContratoAccesoId" = c."Id" AND a."CentroId" = c."CentroId"
                               AND {{OcupanCupo}})
                      FROM public."ContratosAcceso" c
                     WHERE c."Id" = p_contrato
                       AND c."TenantContratistaId" = v_tec
                       AND c."TenantId" <> v_tec
                       AND NOT c."EstaEliminado"
                       AND EXISTS (SELECT 1 FROM public."ProductosContratados" pc
                                    WHERE pc."TenantId" = c."TenantId" AND pc."Linea" = 'Inbound'
                                      AND pc."Estado" = 'Vigente' AND NOT pc."EstaEliminado"
                                      AND pc."VigenteDesdeUtc" <= pg_catalog.clock_timestamp());
            END;
            $$;
            REVOKE ALL ON FUNCTION public.app_inbound_tec_cupo_contrato(uuid) FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;
            GRANT EXECUTE ON FUNCTION public.app_inbound_tec_cupo_contrato(uuid) TO cae_app_runtime;
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(CreaFuncionDecidirAsignacion.ReplaceLineEndings("\n"));
            migrationBuilder.Sql(CreaFuncionCupoContratoTec.ReplaceLineEndings("\n"));
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                DROP FUNCTION public.app_inbound_tec_cupo_contrato(uuid);
                DROP FUNCTION public.app_inbound_tce_decidir_asignacion(uuid, uuid, boolean, boolean);
                """.ReplaceLineEndings("\n"));
        }
    }
}
