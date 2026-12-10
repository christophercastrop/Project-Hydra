using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>
    /// Traza confirmada antes de entregar datos en las lecturas Inbound, PR 1 de 5 (diseño de la coordinadora del 2026-12-10,
    /// opción (a): un testigo de un solo uso por lectura). Hoy las cuatro lecturas <c>SECURITY DEFINER</c> que dejan traza en
    /// <c>AccesosLecturaInbound</c> la insertan en la misma transacción que entrega los datos: si quien llama hace rollback, los
    /// datos ya salieron y la traza desaparece (riesgo de clase aceptado en la #443). El diseño separa la traza de la lectura:
    /// primero se reserva, en una transacción propia que se confirma, y después la lectura <c>_v2</c> (PR 2 a 4) solo entrega
    /// datos contra un testigo cuya transacción de reserva ya está confirmada.
    /// <para>
    /// <b>Esta PR: solo el esquema y la reserva, que todavía no llama nadie.</b> <c>AccesosLecturaInbound</c> gana
    /// <c>"XidReserva" xid8</c> y <c>"ConsumidaEnUtc" timestamptz</c>, que admiten nulos: las trazas anteriores y las que siguen
    /// escribiendo las lecturas v1 quedan con los dos a NULL. Las columnas no entran en el modelo de EF Core, como las de
    /// <c>AlcanceDeConcesionSoloEnSuCreacion</c>: solo las escriben funciones de la base y ni el dominio ni la aplicación las
    /// usan, así que no cambian el modelo ni el snapshot y la ranura anterior no nota el cambio. Ningún lector de C# cambia.
    /// El <c>SELECT</c> de tabla que ya tienen <c>cae_app_runtime</c> y <c>cae_app_soporte</c> las cubre: con el contexto en el
    /// Tenant TEC, la RLS deja ver de sus trazas también si eran reservas y, desde la PR 2, si se consumieron. No dice nada de
    /// otro Tenant que la fila no diga ya.
    /// </para>
    /// <para>
    /// <b>Reserva.</b> <c>app_inbound_reservar_lectura(p_tipo, p_contrato, p_documento)</c> con el contrato de las vecinas
    /// <c>app_inbound_*</c>: propietario de las migraciones, <c>search_path</c> fijo, guardia de FalloCerradoLecturaInbound
    /// justo tras el BEGIN, 42501 sin contexto firmado, 25000 fuera de READ COMMITTED (como la lectura de perfiles y la de
    /// asignaciones), y sin <c>EXECUTE</c> para ningún rol de aplicación en esta PR. El Tenant lector y el usuario salen del contexto firmado,
    /// nunca de un parámetro. El tipo es uno de los cuatro del CHECK <c>CK_AccesosLecturaInbound_DocumentoSegunTipo</c>, y solo la
    /// <c>Apertura</c> lleva Documento, siempre (22023 si no). El gate es el de la lectura del mismo tipo: C1 a C3 de
    /// <c>app_inbound_lectura_del_contrato</c>, la auxiliar de X-1, que se llama y no se copia, para los cuatro; y para la
    /// <c>Apertura</c>, además, que el Documento esté en <c>app_inbound_documentos_del_contrato</c> (Empresa propia única y C4),
    /// como la lectura del archivo. Sin el gate devuelve NULL y no deja fila, sin decir el motivo (B9-3). Con él inserta la
    /// traza en el Tenant TEC (el Tenant propietario), con el consentimiento que la ampara, el Tenant lector, el Tenant de
    /// origen, el usuario, el tipo y el Documento, <c>"XidReserva" = pg_current_xact_id()</c> y <c>"ConsumidaEnUtc"</c> NULL,
    /// y devuelve su Id, que es el testigo. La traza se inserta en la misma sentencia que vuelve a pasar el gate con el mismo
    /// Tenant TEC, consentimiento y Centro (patrón de las lecturas). El día de Madrid y el instante de la traza salen de
    /// <c>clock_timestamp()</c>: <c>now()</c> daría el día anterior en una transacción que cruce la medianoche.
    /// </para>
    /// <para>
    /// <b>Sin guarda de transacción del llamante.</b> La reserva no entrega datos: si la transacción que la contiene hace
    /// rollback, la traza y el testigo desaparecen juntos y la <c>_v2</c> no encontrará el testigo; si sigue abierta,
    /// <c>pg_xact_status</c> dará <c>in progress</c> y la <c>_v2</c> lo rechazará. Por eso la base no rechaza aquí la
    /// transacción del llamante; el lector de la PR 2 sigue sujeto a <c>ExigirFueraDeTransaccion</c>
    /// (<c>LectoresInboundGuardadosTests</c>). Lo que sí cubre el aislamiento es que el gate vea las revocaciones ya confirmadas.
    /// </para>
    /// <para>
    /// <b>Commit duradero.</b> «Confirmada» para <c>pg_xact_status</c> no es «en disco» si la sesión tiene
    /// <c>synchronous_commit = off</c>, que cualquier rol puede poner: la reserva saldría confirmada antes de escribirse el WAL, y
    /// una caída después de entregar los datos perdería la traza. Por eso, una vez insertada la fila, si lo encuentra en <c>off</c>, lo sube a
    /// <c>local</c> hasta el final de la transacción (<c>set_config(..., true)</c>; una cláusula <c>SET</c> de la función se
    /// desharía antes del commit). <c>local</c> exige el volcado local y no rebaja los modos remotos. Residual: dentro de una
    /// transacción explícita, quien llama puede volver a bajarlo antes del <c>COMMIT</c>; el lector de la PR 2 llama en
    /// autocommit.
    /// </para>
    /// <para>
    /// <b>Sin EXECUTE hasta su primer consumidor.</b> <c>REVOKE ALL</c> también a <c>cae_app_runtime</c>, como la lectura de
    /// perfiles en su PR 1 (decisión del 2026-12-08: sin consumidor, sin <c>EXECUTE</c>). Con el permiso y sin lector, el
    /// runtime podría confirmar reservas que nadie consume: el Tenant propietario las vería como «Última lectura» en
    /// <c>ObtenerQuienLeeQuery</c>, y una sola reserva bloquearía el Down (revisión de Codex sobre 89b45299e). El
    /// <c>GRANT EXECUTE</c> a <c>cae_app_runtime</c> llega en la PR 2, con el primer lector que la llama.
    /// </para>
    /// <para>
    /// <b>Down.</b> Exige READ COMMITTED (25000 si no): con la instantánea fijada de REPEATABLE READ o SERIALIZABLE, el
    /// <c>EXISTS</c> no vería una reserva confirmada antes del candado. Se niega si alguna traza tiene <c>"XidReserva"</c> o
    /// <c>"ConsumidaEnUtc"</c>: quitar las columnas haría
    /// pasar una reserva por una lectura entregada. La tabla tiene RLS forzada, así que antes exige un rol que la evite, y el
    /// candado impide que entre una reserva entre la comprobación y el borrado (forma de
    /// <c>AnadeAsignacionYCorteLecturaInbound</c>). Después borra la función y las dos columnas.
    /// </para>
    /// </summary>
    public partial class AnadeReservaDeLecturaInbound : Migration
    {
        public static readonly string AnadeColumnasReserva =
            """
            ALTER TABLE public."AccesosLecturaInbound"
                ADD COLUMN "XidReserva" xid8,
                ADD COLUMN "ConsumidaEnUtc" timestamp with time zone;
            """.ReplaceLineEndings("\n");

        public static readonly string CreaReserva =
            """
            CREATE FUNCTION public.app_inbound_reservar_lectura(p_tipo text, p_contrato uuid, p_documento uuid)
                RETURNS uuid
                LANGUAGE plpgsql VOLATILE SECURITY DEFINER
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
            DECLARE
                v_lector uuid;
                v_usuario uuid;
                v_hoy date;
                v_lec record;
                v_testigo uuid;
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles
                                WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                    RAISE EXCEPTION 'El rol % no evita la RLS: la lectura Inbound no puede comprobar los datos del Tenant propietario', current_user;
                END IF;
                IF NOT COALESCE(public.app_ctx_valido(), false) OR public.app_ctx_tenant_id() IS NULL OR public.app_ctx_usuario_id() IS NULL THEN
                    RAISE EXCEPTION 'Sin contexto firmado con Tenant y usuario: no se lee nada de otro Tenant.' USING ERRCODE = '42501';
                END IF;
                IF pg_catalog.current_setting('transaction_isolation') <> 'read committed' THEN
                    RAISE EXCEPTION 'La reserva de lectura Inbound solo se ejecuta en READ COMMITTED: con otra instantánea no vería una revocación ya confirmada.' USING ERRCODE = '25000';
                END IF;
                IF p_tipo IS NULL OR p_tipo NOT IN ('Listado', 'Apertura', 'Perfiles', 'Asignaciones') THEN
                    RAISE EXCEPTION 'Tipo de lectura Inbound desconocido: %.', p_tipo USING ERRCODE = '22023';
                END IF;
                IF (p_tipo = 'Apertura') <> (p_documento IS NOT NULL) THEN
                    RAISE EXCEPTION 'Solo la Apertura reserva la lectura de un Documento, y siempre con él.' USING ERRCODE = '22023';
                END IF;
                v_lector := public.app_ctx_tenant_id();
                v_usuario := public.app_ctx_usuario_id();
                v_hoy := (pg_catalog.clock_timestamp() AT TIME ZONE 'Europe/Madrid')::date;
                SELECT * INTO v_lec FROM public.app_inbound_lectura_del_contrato(v_lector, p_contrato, v_hoy);
                IF NOT FOUND THEN
                    RETURN NULL;
                END IF;
                v_testigo := public.app_inbound_nuevo_id();
                WITH lec AS MATERIALIZED (
                    SELECT 1 AS ok
                      FROM public.app_inbound_lectura_del_contrato(v_lector, p_contrato, v_hoy) l
                     WHERE l.tenant_contratista = v_lec.tenant_contratista
                       AND l.consentimiento_id = v_lec.consentimiento_id
                       AND l.centro_id = v_lec.centro_id)
                INSERT INTO public."AccesosLecturaInbound" ("Id", "TenantId", "AutorizacionId", "ConsentimientoId", "ContratoAccesoId",
                                                            "TenantLectorId", "TenantOrigenLectorId", "UsuarioId", "DocumentoId", "Tipo", "MomentoUtc",
                                                            "XidReserva", "ConsumidaEnUtc")
                SELECT v_testigo, v_lec.tenant_contratista, NULL::uuid, v_lec.consentimiento_id, p_contrato,
                       v_lector, NULLIF(public.app_ctx_tenant_origen_id(), v_lector), v_usuario, p_documento, p_tipo, pg_catalog.clock_timestamp(),
                       pg_catalog.pg_current_xact_id(), NULL::timestamp with time zone
                  FROM lec
                 WHERE p_tipo <> 'Apertura'
                    OR p_documento IN (SELECT public.app_inbound_documentos_del_contrato(
                                           v_lec.tenant_contratista, v_lector, p_contrato, v_lec.centro_id));
                IF NOT FOUND THEN
                    RETURN NULL;
                END IF;
                IF pg_catalog.current_setting('synchronous_commit') = 'off' THEN
                    PERFORM pg_catalog.set_config('synchronous_commit', 'local', true);
                END IF;
                RETURN v_testigo;
            END;
            $$;
            REVOKE ALL ON FUNCTION public.app_inbound_reservar_lectura(text, uuid, uuid) FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
            """.ReplaceLineEndings("\n");

        // El Down solo corre en READ COMMITTED: con una instantánea fijada antes del candado, el EXISTS no vería una reserva
        // confirmada entre medias. No borra la reserva de nadie: si alguna traza ya tiene XidReserva o ConsumidaEnUtc, se niega. La tabla tiene
        // RLS forzada: un propietario que no la evite vería el EXISTS vacío, así que antes se exige un rol que la evite. El
        // candado impide que entre una reserva entre la comprobación y el borrado de las columnas.
        public static readonly string NegarDownConReservas =
            """
            DO $aislamiento$
            BEGIN
                IF pg_catalog.current_setting('transaction_isolation') <> 'read committed' THEN
                    RAISE EXCEPTION 'AnadeReservaDeLecturaInbound solo se revierte en READ COMMITTED: con otra instantánea no vería las reservas confirmadas antes del candado.' USING ERRCODE = '25000';
                END IF;
            END
            $aislamiento$;
            LOCK TABLE public."AccesosLecturaInbound" IN SHARE ROW EXCLUSIVE MODE;
            DO $migracion$
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles
                                WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                    RAISE EXCEPTION 'AnadeReservaDeLecturaInbound no se revierte con el rol %: no evita la RLS y no vería las reservas que revertir borraría.', current_user;
                END IF;
                IF EXISTS (SELECT 1 FROM public."AccesosLecturaInbound" WHERE "XidReserva" IS NOT NULL OR "ConsumidaEnUtc" IS NOT NULL) THEN
                    RAISE EXCEPTION 'AnadeReservaDeLecturaInbound no se revierte: hay trazas reservadas con testigo, y revertir haría pasar una reserva por una lectura entregada.';
                END IF;
            END
            $migracion$;
            """.ReplaceLineEndings("\n");

        public static readonly string QuitaReserva =
            """
            DROP FUNCTION IF EXISTS public.app_inbound_reservar_lectura(text, uuid, uuid);
            ALTER TABLE public."AccesosLecturaInbound"
                DROP COLUMN "ConsumidaEnUtc",
                DROP COLUMN "XidReserva";
            """.ReplaceLineEndings("\n");

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(AnadeColumnasReserva);
            migrationBuilder.Sql(CreaReserva);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(NegarDownConReservas);
            migrationBuilder.Sql(QuitaReserva);
        }
    }
}
