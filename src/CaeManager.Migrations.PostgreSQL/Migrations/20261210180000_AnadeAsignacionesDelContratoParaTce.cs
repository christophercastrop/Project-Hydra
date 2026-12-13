using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>
    /// Asignaciones confirmables, lectura del Tenant TCE (DECISION_LOG 2026-12-05, D2 y D7): el Gestor CAE del Tenant TCE lee
    /// las asignaciones de Trabajadores del Tenant TEC a un contrato de acceso suyo, en cualquier estado (por confirmar,
    /// Confirmada o Rechazada), para poder decidirlas con <c>app_inbound_tce_decidir_asignacion</c>. Las asignaciones son filas
    /// del Tenant TEC y la RLS las oculta, como debe, a la conexión del Tenant TCE: por eso una función <c>SECURITY DEFINER</c>
    /// con el contrato de las vecinas <c>app_inbound_*</c> (propietario de las migraciones, <c>search_path</c> fijo, guardia de
    /// FalloCerradoLecturaInbound justo tras el BEGIN, 42501 sin contexto firmado, <c>EXECUTE</c> solo para
    /// <c>cae_app_runtime</c>). No toca ninguna otra función, política ni rol; del esquema solo amplía el CHECK de tipo de
    /// <c>AccesosLecturaInbound</c> con <c>Asignaciones</c>, y la ranura anterior no escribe ese tipo.
    /// <para>
    /// <b>Autoridad en la base.</b> El Tenant TCE sale del contexto firmado, nunca de un parámetro; el único parámetro es el
    /// contrato. El gate C1 a C3 (consentimiento sin revocar del Tenant TEC, sin revocación del par, contrato aceptado y
    /// confirmación del Tenant TCE vigente, con el contrato del Tenant TCE en curso, su participación vigente y la línea Inbound
    /// vigente del Tenant TCE) lo decide <c>app_inbound_lectura_del_contrato</c>, la misma auxiliar de X-1, que se llama y no se
    /// copia. Sin él no devuelve nada, sin decir el motivo (B9-3: «Sin consentimiento, nada»). Un contrato de otro Tenant, uno
    /// que no existe o uno sin el gate dan la misma lista vacía. Solo las asignaciones que nombran a este Tenant TCE, a ese
    /// contrato y al Centro que el contrato tiene hoy, de Trabajadores no eliminados ni anonimizados, como la decisión: una
    /// fila inventada no aparece. Sin retirar, o Rechazadas aunque el Tenant TEC las haya retirado después (D2: el Tenant TCE
    /// conserva en su lista lo que rechazó); una retirada por confirmar o Confirmada ya no sale. La aplicación comprueba
    /// <c>GestionarInbound</c>, el lado de gestión y el ámbito efectivo (<c>ObtenerAsignacionesContratoAccesoQuery</c>).
    /// Con papel Inbound en una petición Inbound (Q25), la cartera Inbound determina la cola por defecto sin limitar ese ámbito.
    /// </para>
    /// <para>
    /// <b>Qué devuelve (D7).</b> Nombre y apellidos del Trabajador en los tres estados, con el gate C1 a C3; el DNI solo
    /// mientras la asignación está Confirmada (NULL si no, también en una Rechazada tras confirmar, porque el rechazo corta la
    /// lectura como en D8). Las Rechazadas siguen en la lista (D2). Nunca el autor de la asignación ni quién la retiró.
    /// </para>
    /// <para>
    /// <b>Con traza (DN-c).</b> Como la lectura vecina de perfiles (<c>app_inbound_perfiles_del_contrato</c>), cada lectura que
    /// el gate da deja una fila <c>Asignaciones</c> en <c>AccesosLecturaInbound</c>, en el Tenant TEC (el Tenant propietario),
    /// con el consentimiento que la amparó, el Tenant lector, el Tenant de origen y el usuario del contexto firmado, sin
    /// Documento; también si la lista sale vacía. Una lectura que el gate niega no deja fila. La traza se inserta en la misma
    /// sentencia que lee, así que la función es VOLATILE.
    /// </para>
    /// <para>
    /// <b>READ COMMITTED y fuera de transacción.</b> La comprobación previa (<c>v_lec</c>) solo sirve para salir pronto: en READ
    /// COMMITTED cada sentencia toma su instantánea, y quien decide es la llamada a <c>app_inbound_lectura_del_contrato</c>
    /// dentro de la sentencia que lee y traza, con el mismo Tenant TEC, consentimiento y Centro. Por eso la función se niega
    /// (25000) fuera de READ COMMITTED: en REPEATABLE READ o SERIALIZABLE las dos comprobaciones verían la instantánea de la
    /// transacción y no una revocación confirmada después. Que la traza no la deshaga el rollback de una transacción del
    /// llamante no lo garantiza el SQL: lo garantiza el lector, <c>LectorAsignacionesContratoTceEnBase</c>, que rechaza toda
    /// transacción antes de llamar (<c>ExigirFueraDeTransaccion</c>).
    /// </para>
    /// <para>
    /// <b>Fecha del gate.</b> El día de Madrid sale de <c>clock_timestamp()</c> y no de <c>now()</c>: en una transacción que
    /// cruce la medianoche, <c>now()</c> seguiría dando el día anterior y alargaría la vigencia del contrato o de la
    /// participación. La traza lleva el mismo instante de reloj.
    /// </para>
    /// <para>
    /// <b>Down.</b> Borra la función y devuelve el CHECK anterior. El CHECK se valida contra todas las filas, sin RLS: con
    /// una traza <c>Asignaciones</c> el Down falla y la transacción de la migración lo deshace todo, como en
    /// <c>AnadeLecturaPerfilesDelContratoInbound</c>.
    /// </para>
    /// </summary>
    public partial class AnadeAsignacionesDelContratoParaTce : Migration
    {
        public static readonly string CreaLecturaTce =
            """
            CREATE FUNCTION public.app_inbound_tce_asignaciones_del_contrato(p_contrato uuid)
                RETURNS TABLE("AsignacionId" uuid, "TrabajadorId" uuid, "Nombre" text, "Apellidos" text, "Dni" text, "Estado" text,
                              "CentroId" uuid, "AsignadaEnUtc" timestamp with time zone, "DecididaEnUtc" timestamp with time zone)
                LANGUAGE plpgsql VOLATILE SECURITY DEFINER
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
            #variable_conflict use_column
            DECLARE
                v_tce uuid;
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
                IF pg_catalog.current_setting('transaction_isolation') <> 'read committed' THEN
                    RAISE EXCEPTION 'La lectura de asignaciones Inbound solo se ejecuta en READ COMMITTED: con otra instantánea no vería una revocación ya confirmada.' USING ERRCODE = '25000';
                END IF;
                v_tce := public.app_ctx_tenant_id();
                v_usuario := public.app_ctx_usuario_id();
                v_hoy := (pg_catalog.clock_timestamp() AT TIME ZONE 'Europe/Madrid')::date;
                SELECT * INTO v_lec FROM public.app_inbound_lectura_del_contrato(v_tce, p_contrato, v_hoy);
                IF NOT FOUND THEN
                    RETURN;
                END IF;
                RETURN QUERY
                    WITH lec AS MATERIALIZED (
                        SELECT 1 AS ok
                          FROM public.app_inbound_lectura_del_contrato(v_tce, p_contrato, v_hoy) l
                         WHERE l.tenant_contratista = v_lec.tenant_contratista
                           AND l.consentimiento_id = v_lec.consentimiento_id
                           AND l.centro_id = v_lec.centro_id),
                    traza AS (
                        INSERT INTO public."AccesosLecturaInbound" ("Id", "TenantId", "AutorizacionId", "ConsentimientoId", "ContratoAccesoId",
                                                                    "TenantLectorId", "TenantOrigenLectorId", "UsuarioId", "DocumentoId", "Tipo", "MomentoUtc")
                        SELECT public.app_inbound_nuevo_id(), v_lec.tenant_contratista, NULL::uuid, v_lec.consentimiento_id, p_contrato,
                               v_tce, NULLIF(public.app_ctx_tenant_origen_id(), v_tce), v_usuario, NULL::uuid, 'Asignaciones', pg_catalog.clock_timestamp()
                          FROM lec)
                    SELECT a."Id", a."TrabajadorId", t."Nombre"::text, t."Apellidos"::text,
                           CASE WHEN a."Estado" = 'Confirmada' THEN t."Dni"::text END,
                           a."Estado"::text, a."CentroId", a."AsignadaEnUtc", a."DecididaEnUtc"
                      FROM public."AsignacionesTrabajadorContratoAcceso" a
                      JOIN public."Trabajadores" t ON t."TenantId" = a."TenantId" AND t."Id" = a."TrabajadorId"
                     WHERE a."TenantId" = v_lec.tenant_contratista AND a."TenantTceId" = v_tce
                       AND a."ContratoAccesoId" = p_contrato AND a."CentroId" = v_lec.centro_id
                       AND EXISTS (SELECT 1 FROM lec)
                       AND (a."RetiradaEnUtc" IS NULL OR a."Estado" = 'Rechazada')
                       AND NOT t."EstaEliminado" AND t."AnonimizadoEnUtc" IS NULL
                     ORDER BY t."Apellidos", t."Nombre", a."AsignadaEnUtc", a."Id";
            END;
            $$;
            REVOKE ALL ON FUNCTION public.app_inbound_tce_asignaciones_del_contrato(uuid) FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;
            GRANT EXECUTE ON FUNCTION public.app_inbound_tce_asignaciones_del_contrato(uuid) TO cae_app_runtime;
            """.ReplaceLineEndings("\n");

        public const string BorraLecturaTce = "DROP FUNCTION IF EXISTS public.app_inbound_tce_asignaciones_del_contrato(uuid);";

        /// <summary>El CHECK de tipo vigente desde <c>AnadeLecturaPerfilesDelContratoInbound</c>, al que vuelve el Down.</summary>
        public const string TipoSinAsignaciones =
            "(\"Tipo\" IN ('Listado', 'Perfiles') AND \"DocumentoId\" IS NULL) OR (\"Tipo\" = 'Apertura' AND \"DocumentoId\" IS NOT NULL)";

        /// <summary>El CHECK de tipo con la traza <c>Asignaciones</c>, también sin Documento.</summary>
        public const string TipoConAsignaciones =
            "(\"Tipo\" IN ('Listado', 'Perfiles', 'Asignaciones') AND \"DocumentoId\" IS NULL) OR (\"Tipo\" = 'Apertura' AND \"DocumentoId\" IS NOT NULL)";

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_AccesosLecturaInbound_DocumentoSegunTipo",
                table: "AccesosLecturaInbound");

            migrationBuilder.AddCheckConstraint(
                name: "CK_AccesosLecturaInbound_DocumentoSegunTipo",
                table: "AccesosLecturaInbound",
                sql: TipoConAsignaciones);

            migrationBuilder.Sql(CreaLecturaTce);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(BorraLecturaTce);

            // Se valida contra todas las filas, sin RLS: con una traza Asignaciones el Down falla aquí y la transacción de la
            // migración lo deshace todo.
            migrationBuilder.DropCheckConstraint(
                name: "CK_AccesosLecturaInbound_DocumentoSegunTipo",
                table: "AccesosLecturaInbound");

            migrationBuilder.AddCheckConstraint(
                name: "CK_AccesosLecturaInbound_DocumentoSegunTipo",
                table: "AccesosLecturaInbound",
                sql: TipoSinAsignaciones);
        }
    }
}
