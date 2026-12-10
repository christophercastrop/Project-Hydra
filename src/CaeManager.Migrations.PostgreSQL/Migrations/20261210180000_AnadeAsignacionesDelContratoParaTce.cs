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
    /// <c>cae_app_runtime</c>). Aditiva: no toca ninguna función, tabla, política ni rol, y la ranura anterior no la conoce.
    /// <para>
    /// <b>Autoridad en la base.</b> El Tenant TCE sale del contexto firmado, nunca de un parámetro; el único parámetro es el
    /// contrato. El gate C1 a C3 (consentimiento sin revocar del Tenant TEC, sin revocación del par, contrato aceptado y
    /// confirmación del Tenant TCE vigente, con el contrato del Tenant TCE en curso, su participación vigente y la línea Inbound
    /// vigente del Tenant TCE) lo decide <c>app_inbound_lectura_del_contrato</c>, la misma auxiliar de X-1, que se llama y no se
    /// copia. Sin él no devuelve nada, sin decir el motivo (B9-3: «Sin consentimiento, nada»). Un contrato de otro Tenant, uno
    /// que no existe o uno sin el gate dan la misma lista vacía. Solo las asignaciones que nombran a este Tenant TCE, a ese
    /// contrato y al Centro que el contrato tiene hoy, de Trabajadores no eliminados ni anonimizados, como la decisión: una
    /// fila inventada no aparece. Sin retirar, o Rechazadas aunque el Tenant TEC las haya retirado después (D2: el Tenant TCE
    /// conserva en su lista lo que rechazó); una retirada por confirmar o Confirmada ya no sale. La capacidad <c>GestionarInbound</c>, el lado de gestión y la cartera
    /// los comprueba la aplicación (<c>ObtenerAsignacionesContratoAccesoQuery</c>): la base no conoce las Asignaciones de
    /// Cartera.
    /// </para>
    /// <para>
    /// <b>Qué devuelve (D7).</b> Nombre y apellidos del Trabajador en los tres estados, con el gate C1 a C3; el DNI solo
    /// mientras la asignación está Confirmada (NULL si no, también en una Rechazada tras confirmar, porque el rechazo corta la
    /// lectura como en D8). Las Rechazadas siguen en la lista (D2). Nunca el autor de la asignación ni quién la retiró.
    /// </para>
    /// <para>
    /// <b>Sin traza.</b> STABLE y sin escritura, como <c>app_inbound_tce_asignaciones_confirmadas</c>: no inserta en
    /// <c>AccesosLecturaInbound</c>. Decisión abierta: el listado de Documentos y la lectura de perfiles (DN-c) sí trazan. Por eso no exige READ COMMITTED ni lector fuera de transacción: una única sentencia lee y
    /// comprueba el gate en la misma instantánea.
    /// </para>
    /// <para>
    /// <b>Down.</b> Borra la función; no hay datos que dependan de ella.
    /// </para>
    /// </summary>
    public partial class AnadeAsignacionesDelContratoParaTce : Migration
    {
        public static readonly string CreaLecturaTce =
            """
            CREATE FUNCTION public.app_inbound_tce_asignaciones_del_contrato(p_contrato uuid)
                RETURNS TABLE("AsignacionId" uuid, "TrabajadorId" uuid, "Nombre" text, "Apellidos" text, "Dni" text, "Estado" text,
                              "CentroId" uuid, "AsignadaEnUtc" timestamp with time zone, "DecididaEnUtc" timestamp with time zone)
                LANGUAGE plpgsql STABLE SECURITY DEFINER
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
            #variable_conflict use_column
            DECLARE
                v_tce uuid;
                v_hoy date;
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles
                                WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                    RAISE EXCEPTION 'El rol % no evita la RLS: la lectura Inbound no puede comprobar los datos del Tenant propietario', current_user;
                END IF;
                IF NOT COALESCE(public.app_ctx_valido(), false) OR public.app_ctx_tenant_id() IS NULL OR public.app_ctx_usuario_id() IS NULL THEN
                    RAISE EXCEPTION 'Sin contexto firmado con Tenant y usuario: no se lee nada de otro Tenant.' USING ERRCODE = '42501';
                END IF;
                v_tce := public.app_ctx_tenant_id();
                v_hoy := (pg_catalog.now() AT TIME ZONE 'Europe/Madrid')::date;

                RETURN QUERY
                    SELECT a."Id", a."TrabajadorId", t."Nombre"::text, t."Apellidos"::text,
                           CASE WHEN a."Estado" = 'Confirmada' THEN t."Dni"::text END,
                           a."Estado"::text, a."CentroId", a."AsignadaEnUtc", a."DecididaEnUtc"
                      FROM (SELECT DISTINCT l.tenant_contratista, l.centro_id
                              FROM public.app_inbound_lectura_del_contrato(v_tce, p_contrato, v_hoy) l) lec
                      JOIN public."AsignacionesTrabajadorContratoAcceso" a
                        ON a."TenantId" = lec.tenant_contratista AND a."TenantTceId" = v_tce
                       AND a."ContratoAccesoId" = p_contrato AND a."CentroId" = lec.centro_id
                      JOIN public."Trabajadores" t ON t."TenantId" = a."TenantId" AND t."Id" = a."TrabajadorId"
                     WHERE (a."RetiradaEnUtc" IS NULL OR a."Estado" = 'Rechazada')
                       AND NOT t."EstaEliminado" AND t."AnonimizadoEnUtc" IS NULL
                     ORDER BY t."Apellidos", t."Nombre", a."AsignadaEnUtc", a."Id";
            END;
            $$;
            REVOKE ALL ON FUNCTION public.app_inbound_tce_asignaciones_del_contrato(uuid) FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;
            GRANT EXECUTE ON FUNCTION public.app_inbound_tce_asignaciones_del_contrato(uuid) TO cae_app_runtime;
            """.ReplaceLineEndings("\n");

        public const string BorraLecturaTce = "DROP FUNCTION IF EXISTS public.app_inbound_tce_asignaciones_del_contrato(uuid);";

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(CreaLecturaTce);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(BorraLecturaTce);
        }
    }
}
