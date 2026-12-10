using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>
    /// Traza confirmada antes de entregar datos en las lecturas Inbound, PR 2 de 5 (diseño de la coordinadora del 2026-12-10,
    /// opción (a)): la lectura de las asignaciones de un contrato para el Tenant TCE pasa a entregar datos solo contra un testigo
    /// cuya reserva ya está confirmada. Hasta ahora <c>app_inbound_tce_asignaciones_del_contrato</c> inserta la traza en la
    /// misma transacción que entrega las filas, y un rollback de quien llama se la lleva.
    /// <para>
    /// <b>Qué cambia.</b> (1) <c>GRANT EXECUTE</c> de <c>app_inbound_reservar_lectura</c> (de <c>AnadeReservaDeLecturaInbound</c>)
    /// a <c>cae_app_runtime</c>, ahora que tiene consumidor: <c>LectorAsignacionesContratoTceEnBase</c>. (2) La lectura
    /// <c>app_inbound_tce_asignaciones_del_contrato_v2(p_contrato, p_testigo)</c>, con el contrato de las vecinas
    /// <c>app_inbound_*</c>: propietario de las migraciones, <c>search_path</c> fijo, guardia de FalloCerradoLecturaInbound justo
    /// tras el BEGIN, 42501 sin contexto firmado, 25000 fuera de READ COMMITTED y <c>EXECUTE</c> solo para
    /// <c>cae_app_runtime</c>. (3) La reserva (<c>CREATE OR REPLACE</c>, misma firma, DEFINER y <c>search_path</c>) solo admite
    /// los tipos que ya tienen una <c>_v2</c> que los consuma, hoy <c>Asignaciones</c>; <c>Listado</c>, <c>Apertura</c> y
    /// <c>Perfiles</c> responden 0A000 sin dejar fila (revisión de Codex sobre c8fe04e38: una reserva sin consumidor adelanta la
    /// «Última lectura» que ve el Tenant TEC sin entregar datos). Las PR 3 y 4 amplían la lista con su <c>_v2</c>. La v1 sigue
    /// existiendo para la ranura anterior del relevo azul/verde; se retira en la PR 5.
    /// </para>
    /// <para>
    /// <b>El testigo.</b> La v2 no inserta traza: toma con <c>FOR UPDATE SKIP LOCKED</c> la que dejó la reserva (si otra
    /// lectura la tiene bloqueada, no espera y no devuelve filas; esperar y leer la hora antes del bloqueo dejaba pasar un testigo
    /// caducado o el día anterior, revisión de Codex). La hora y el día de las comprobaciones salen de <c>clock_timestamp()</c>
    /// después de tomar el bloqueo, y la sentencia final las vuelve a leer con su propio reloj, después de tomar los bloqueos de
    /// tabla que pudiera esperar: repite el gate con el día de ese momento y solo consume un testigo que siga teniendo menos de
    /// 30 s (revisor-puente). Exige, en este orden, que
    /// exista y sea una reserva (<c>"XidReserva"</c> no nulo), que no esté consumida, que sea de tipo <c>Asignaciones</c> sin
    /// Documento, del mismo contrato, del mismo Tenant lector, usuario y Tenant de origen del contexto firmado, y que tenga menos
    /// de 30 s; después, que <c>pg_xact_status("XidReserva")</c> sea <c>committed</c>. La antigüedad va antes que
    /// <c>pg_xact_status</c> porque esta falla con una xid del futuro, la de una traza que llega de otro clúster restaurado. Con
    /// la reserva y la lectura en la misma transacción (<c>BEGIN; reservar; leer</c>, o un único mensaje simple) la xid está
    /// <c>in progress</c> y no hay filas. Después pasa el gate C1 a C3 de <c>app_inbound_lectura_del_contrato</c> y exige que el
    /// Tenant TEC y el consentimiento sean los de la traza. La sentencia que lee vuelve a pasar el gate con el mismo Tenant TEC,
    /// consentimiento y Centro, marca <c>"ConsumidaEnUtc"</c> y solo entrega filas si lo marcó. Si algo falla no devuelve filas,
    /// sin decir el motivo (B9-3). Lo que devuelve es lo mismo que la v1 (D7).
    /// </para>
    /// <para>
    /// <b>Residual declarado (diseño).</b> Si la transacción de la lectura hace rollback, el consumo también se deshace y el
    /// testigo sirve otra vez durante sus 30 s; cada uso sigue teniendo una traza confirmada. La traza pasa a significar «lectura
    /// autorizada y pedida»: si una revocación cae entre la reserva y la lectura, queda una traza sin datos.
    /// </para>
    /// <para>
    /// <b>Down.</b> Quita el <c>EXECUTE</c> de la reserva al runtime, borra la v2 y devuelve la reserva a la definición de la
    /// PR 1. No toca filas: las trazas reservadas o
    /// consumidas las protege el Down de <c>AnadeReservaDeLecturaInbound</c>.
    /// </para>
    /// </summary>
    public partial class AnadeLecturaAsignacionesConTestigo : Migration
    {
        public static readonly string CreaLecturaConTestigo =
            """
            CREATE FUNCTION public.app_inbound_tce_asignaciones_del_contrato_v2(p_contrato uuid, p_testigo uuid)
                RETURNS TABLE("AsignacionId" uuid, "TrabajadorId" uuid, "Nombre" text, "Apellidos" text, "Dni" text, "Estado" text,
                              "CentroId" uuid, "AsignadaEnUtc" timestamp with time zone, "DecididaEnUtc" timestamp with time zone)
                LANGUAGE plpgsql VOLATILE SECURITY DEFINER
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
            #variable_conflict use_column
            DECLARE
                v_tce uuid;
                v_usuario uuid;
                v_ahora timestamp with time zone;
                v_hoy date;
                v_reserva record;
                v_lec record;
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles
                                WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                    RAISE EXCEPTION 'El rol % no evita la RLS: la lectura Inbound no puede comprobar los datos del Tenant propietario', current_user;
                END IF;
                IF NOT COALESCE(public.app_ctx_valido(), false) OR public.app_ctx_tenant_id() IS NULL OR public.app_ctx_usuario_id() IS NULL THEN
                    RAISE EXCEPTION 'Sin contexto firmado con Tenant y usuario: no se lee nada de otro Tenant.' USING ERRCODE = '42501';
                END IF;
                IF pg_catalog.current_setting('transaction_isolation') <> 'read committed' THEN
                    RAISE EXCEPTION 'La lectura de asignaciones Inbound solo se ejecuta en READ COMMITTED: con otra instantánea no vería una revocación ya confirmada.' USING ERRCODE = '25000';
                END IF;
                v_tce := public.app_ctx_tenant_id();
                v_usuario := public.app_ctx_usuario_id();
                SELECT r."TenantId", r."ConsentimientoId", r."ContratoAccesoId", r."TenantLectorId", r."TenantOrigenLectorId", r."UsuarioId",
                       r."DocumentoId", r."Tipo", r."MomentoUtc", r."XidReserva", r."ConsumidaEnUtc"
                  INTO v_reserva
                  FROM public."AccesosLecturaInbound" r
                 WHERE r."Id" = p_testigo
                   FOR UPDATE SKIP LOCKED;
                IF NOT FOUND THEN
                    RETURN;
                END IF;
                v_ahora := pg_catalog.clock_timestamp();
                v_hoy := (v_ahora AT TIME ZONE 'Europe/Madrid')::date;
                IF v_reserva."XidReserva" IS NULL
                   OR v_reserva."ConsumidaEnUtc" IS NOT NULL
                   OR v_reserva."Tipo" IS DISTINCT FROM 'Asignaciones'
                   OR v_reserva."DocumentoId" IS NOT NULL
                   OR v_reserva."ContratoAccesoId" IS DISTINCT FROM p_contrato
                   OR v_reserva."TenantLectorId" IS DISTINCT FROM v_tce
                   OR v_reserva."UsuarioId" IS DISTINCT FROM v_usuario
                   OR v_reserva."TenantOrigenLectorId" IS DISTINCT FROM NULLIF(public.app_ctx_tenant_origen_id(), v_tce)
                   OR NOT (v_reserva."MomentoUtc" > v_ahora - interval '30 seconds' AND v_reserva."MomentoUtc" <= v_ahora) THEN
                    RETURN;
                END IF;
                IF pg_catalog.pg_xact_status(v_reserva."XidReserva") IS DISTINCT FROM 'committed' THEN
                    RETURN;
                END IF;
                SELECT * INTO v_lec FROM public.app_inbound_lectura_del_contrato(v_tce, p_contrato, v_hoy);
                IF NOT FOUND THEN
                    RETURN;
                END IF;
                IF v_lec.tenant_contratista IS DISTINCT FROM v_reserva."TenantId"
                   OR v_lec.consentimiento_id IS DISTINCT FROM v_reserva."ConsentimientoId" THEN
                    RETURN;
                END IF;
                RETURN QUERY
                    WITH lec AS MATERIALIZED (
                        SELECT 1 AS ok
                          FROM public.app_inbound_lectura_del_contrato(v_tce, p_contrato, (pg_catalog.clock_timestamp() AT TIME ZONE 'Europe/Madrid')::date) l
                         WHERE l.tenant_contratista = v_lec.tenant_contratista
                           AND l.consentimiento_id = v_lec.consentimiento_id
                           AND l.centro_id = v_lec.centro_id),
                    consumo AS (
                        UPDATE public."AccesosLecturaInbound" r
                           SET "ConsumidaEnUtc" = pg_catalog.clock_timestamp()
                         WHERE r."Id" = p_testigo AND r."ConsumidaEnUtc" IS NULL
                           AND r."MomentoUtc" > pg_catalog.clock_timestamp() - interval '30 seconds'
                           AND EXISTS (SELECT 1 FROM lec)
                        RETURNING r."Id")
                    SELECT a."Id", a."TrabajadorId", t."Nombre"::text, t."Apellidos"::text,
                           CASE WHEN a."Estado" = 'Confirmada' THEN t."Dni"::text END,
                           a."Estado"::text, a."CentroId", a."AsignadaEnUtc", a."DecididaEnUtc"
                      FROM public."AsignacionesTrabajadorContratoAcceso" a
                      JOIN public."Trabajadores" t ON t."TenantId" = a."TenantId" AND t."Id" = a."TrabajadorId"
                     WHERE a."TenantId" = v_lec.tenant_contratista AND a."TenantTceId" = v_tce
                       AND a."ContratoAccesoId" = p_contrato AND a."CentroId" = v_lec.centro_id
                       AND EXISTS (SELECT 1 FROM consumo)
                       AND (a."RetiradaEnUtc" IS NULL OR a."Estado" = 'Rechazada')
                       AND NOT t."EstaEliminado" AND t."AnonimizadoEnUtc" IS NULL
                     ORDER BY t."Apellidos", t."Nombre", a."AsignadaEnUtc", a."Id";
            END;
            $$;
            REVOKE ALL ON FUNCTION public.app_inbound_tce_asignaciones_del_contrato_v2(uuid, uuid) FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;
            GRANT EXECUTE ON FUNCTION public.app_inbound_tce_asignaciones_del_contrato_v2(uuid, uuid) TO cae_app_runtime;
            GRANT EXECUTE ON FUNCTION public.app_inbound_reservar_lectura(text, uuid, uuid) TO cae_app_runtime;
            """.ReplaceLineEndings("\n");

        /// <summary>
        /// La reserva de la PR 1 con una sola diferencia: después de las dos comprobaciones 22023, solo admite los tipos que ya
        /// tienen una <c>_v2</c> que los consuma, hoy <c>Asignaciones</c>; los demás tipos conocidos responden 0A000 y no dejan
        /// fila. Se deriva del texto de <c>AnadeReservaDeLecturaInbound</c> y falla al cargar si el ancla ya no está.
        /// </summary>
        public static readonly string ReservaSoloConConsumidor = SoloConConsumidor(AnadeReservaDeLecturaInbound.CreaReserva);

        public const string TiposConConsumidor =
            "    IF p_tipo <> 'Asignaciones' THEN\n" +
            "        RAISE EXCEPTION 'La reserva de lectura Inbound de tipo % todavía no tiene una lectura que la consuma.', p_tipo USING ERRCODE = '0A000';\n" +
            "    END IF;\n";

        private const string AnclaTiposConConsumidor = "    v_lector := public.app_ctx_tenant_id();\n";

        public static readonly string QuitaLecturaConTestigo =
            """
            REVOKE EXECUTE ON FUNCTION public.app_inbound_reservar_lectura(text, uuid, uuid) FROM cae_app_runtime;
            DROP FUNCTION IF EXISTS public.app_inbound_tce_asignaciones_del_contrato_v2(uuid, uuid);
            """.ReplaceLineEndings("\n");

        /// <summary>El Down devuelve la reserva a la definición de la PR 1, que admite los cuatro tipos y no tiene EXECUTE.</summary>
        public static readonly string RestauraReservaDeLaPr1 = Reemplazable(AnadeReservaDeLecturaInbound.CreaReserva);

        private static string Reemplazable(string crea) =>
            crea.StartsWith("CREATE FUNCTION ", StringComparison.Ordinal)
                ? "CREATE OR REPLACE FUNCTION " + crea["CREATE FUNCTION ".Length..]
                : throw new InvalidOperationException("La reserva de la PR 1 ya no empieza por CREATE FUNCTION.");

        private static string SoloConConsumidor(string crea)
        {
            var indice = crea.IndexOf(AnclaTiposConConsumidor, StringComparison.Ordinal);
            if (indice < 0 || crea.IndexOf(AnclaTiposConConsumidor, indice + 1, StringComparison.Ordinal) >= 0)
                throw new InvalidOperationException("La reserva de la PR 1 no tiene una sola vez el ancla de los tipos con consumidor.");
            return Reemplazable(crea.Insert(indice, TiposConConsumidor));
        }

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(ReservaSoloConConsumidor);
            migrationBuilder.Sql(CreaLecturaConTestigo);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(QuitaLecturaConTestigo);
            migrationBuilder.Sql(RestauraReservaDeLaPr1);
        }
    }
}
