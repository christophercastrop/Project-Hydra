using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>
    /// Asignar Trabajadores del Tenant TEC a un contrato de acceso (revisión Codex de la PR #483, hallazgo 1): el singular y el
    /// lote solo miraban el vínculo del contrato (<c>app_inbound_tec_contratos_vinculados()</c>, que filtra por la columna de
    /// compatibilidad <c>TenantContratistaId</c>), así que un vínculo histórico bastaba para asignar: con la Participación del
    /// Tenant TEC retirada o anulada, o con el contrato ya cerrado.
    /// <para>
    /// Añade <c>app_inbound_tec_participacion_asignable(p_contrato)</c>, <c>SECURITY DEFINER</c> con el contrato de
    /// <c>app_inbound_tec_participacion_vigente()</c>: la guardia de FalloCerradoLecturaInbound justo tras el BEGIN, la del
    /// contexto firmado (42501), el Tenant TEC del contexto y nunca de un parámetro (<c>p_contrato</c> solo filtra: un id de
    /// otro Tenant TEC no devuelve nada), <c>search_path</c> fijo, <c>REVOKE</c> a <c>PUBLIC</c> y a los otros dos roles de
    /// aplicación y <c>EXECUTE</c> solo para <c>cae_app_runtime</c>, porque nace con su consumidor
    /// (<c>LectorContratosVinculadosTecEnBase.ContratoAdmiteAsignacionesAsync</c>, que usan los dos Commands de asignar y la
    /// Query del detalle). Devuelve el id del contrato pedido, como mucho una fila, si está vinculado (mismo <c>WHERE</c> que
    /// las otras dos, línea Inbound del Tenant TCE incluida) y hoy admite asignaciones (CONTRATO de la coordinadora,
    /// 2026-12-10):
    /// <list type="bullet">
    /// <item>el contrato no está en un estado terminal: Pendiente de confirmar, Activo o Suspendido, y sin cierre real;</item>
    /// <item>el Tenant TEC del contexto tiene en él una Participación Activa, no eliminada (ni Retirada ni Anulada);</item>
    /// <item>sin mirar fechas: se asigna también a un contrato aceptado que aún no ha empezado, y a uno Pendiente de confirmar
    /// (la asignación queda lista si se acepta; dar lectura lo sigue decidiendo <c>app_inbound_tenant_contratista_del_contrato</c>).</item>
    /// </list>
    /// Nada de la Participación, de sus Empresas ni de quién la retiró sale de la función.
    /// </para>
    /// <para>
    /// Bloqueo (rondas 2 y 3 de la PR #483): en el mismo statement que lee, toma <c>FOR SHARE</c> de la fila del contrato pedido
    /// y de las Participaciones Activas del Tenant TEC en él, y de nada más (ni de otros contratos del Tenant TEC ni de otros
    /// Tenants TCE). Lo puede hacer porque es DEFINER (el propietario evita la RLS y tiene UPDATE), y por eso es VOLATILE. El
    /// bloqueo dura hasta el final de la transacción que la llama: los Commands de asignar la llaman dentro de la transacción del
    /// guardado, antes del INSERT, así que una finalización, una suspensión o una retirada de esas filas espera al COMMIT; si
    /// confirmó antes, PostgreSQL vuelve a evaluar la fila nueva (EvalPlanQual) y el contrato no sale. Llamada fuera de una
    /// transacción (la Query del detalle), los bloqueos se sueltan al acabar el statement.
    /// </para>
    /// <para>
    /// Serialización por contrato (ronda 3 de Codex en la PR #483): dos lotes del mismo Tenant TEC sobre el mismo contrato
    /// llegaban los dos al guardado (FOR SHARE es compatible) y podían interbloquearse (40P01) en el índice único de las
    /// asignaciones, con un orden de inserción no fijado. Antes de leer, la función toma
    /// <c>pg_advisory_xact_lock(hashtextextended('inbound.asignacion:' || p_contrato, 0))</c>, un espacio de clave propio
    /// que no usa ningún otro candado del repositorio, y solo si el contrato está vinculado al Tenant TEC del contexto: un
    /// id ajeno o inexistente no toma el candado ni bloquea a nadie. Dura hasta el final de la transacción: el segundo lote
    /// espera al COMMIT del primero y, al leer después, ve sus asignaciones (YaAsignado). Contratos distintos no se esperan.
    /// Llamada en autocommit (la Query del detalle), espera a una asignación en curso del mismo contrato y lo suelta al acabar.
    /// </para>
    /// <para>
    /// Consecuencias declaradas:
    /// <list type="bullet">
    /// <item>la decisión del Tenant TCE sobre una asignación de ese mismo contrato (<c>app_inbound_tce_decidir_asignacion</c>,
    /// FOR NO KEY UPDATE del contrato) y una asignación del Tenant TEC en curso ahora se esperan entre sí; la frase «dar de alta
    /// una asignación del contrato no espera a una decisión» de <c>AnadeDecisionAsignacionesTce</c> ya no vale para este camino.
    /// Solo afecta al mismo contrato y dura lo que la transacción de asignar;</item>
    /// <item>la línea Inbound del Tenant TCE (<c>ProductosContratados</c>) no se bloquea: un cambio suyo confirmado durante la
    /// asignación no se ve, y no da lectura (la vuelve a exigir <c>app_inbound_tenant_contratista_del_contrato</c>);</item>
    /// <item>una Participación Activa nueva que se confirme después de la instantánea del statement no se ve: el contrato sale
    /// como no asignable (falla cerrado);</item>
    /// <item>durante el relevo azul/verde, la ranura anterior asigna sin llamar a la función y no toma el candado: un lote suyo
    /// y uno de la ranura nueva sobre el mismo contrato aún pueden dar 40P01. La transacción se deshace entera y la estrategia
    /// de reintentos lo trata como transitorio; desaparece al retirarse la ranura anterior.</item>
    /// </list>
    /// </para>
    /// <para>
    /// Compatibilidad: aditiva. La ranura anterior del relevo azul/verde no llama a la función nueva y sigue asignando con el
    /// criterio de antes hasta retirarse. El Down la borra.
    /// </para>
    /// </summary>
    public partial class AnadeParticipacionAsignableContratosTec : Migration
    {
        public static readonly string FuncionParticipacionAsignable =
            """
            CREATE FUNCTION public.app_inbound_tec_participacion_asignable(p_contrato uuid)
                RETURNS TABLE("ContratoAccesoId" uuid)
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
                IF EXISTS (SELECT 1 FROM public."ContratosAcceso" c
                            WHERE c."Id" = p_contrato
                              AND c."TenantContratistaId" = v_tec AND c."TenantId" <> v_tec AND NOT c."EstaEliminado") THEN
                    PERFORM pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtextextended('inbound.asignacion:' || p_contrato::text, 0));
                END IF;
                RETURN QUERY
                    SELECT DISTINCT s."Id"
                      FROM (SELECT c."Id"
                              FROM public."ContratosAcceso" c
                              JOIN public."ParticipacionesContratoAcceso" pa
                                ON pa."TenantId" = c."TenantId" AND pa."ContratoAccesoId" = c."Id"
                             WHERE c."TenantContratistaId" = v_tec AND c."TenantId" <> v_tec AND NOT c."EstaEliminado"
                               AND c."Id" = p_contrato
                               AND c."Estado" IN ('PendienteDeConfirmar', 'Activo', 'Suspendido')
                               AND c."FechaCierreReal" IS NULL
                               AND pa."TenantContratistaId" = v_tec
                               AND NOT pa."EstaEliminado"
                               AND pa."Estado" = 'Activa'
                               AND EXISTS (SELECT 1 FROM public."ProductosContratados" pc
                                            WHERE pc."TenantId" = c."TenantId" AND pc."Linea" = 'Inbound'
                                              AND pc."Estado" = 'Vigente' AND NOT pc."EstaEliminado"
                                              AND pc."VigenteDesdeUtc" <= pg_catalog.clock_timestamp())
                               FOR SHARE OF c, pa) s;
            END;
            $$;
            REVOKE ALL ON FUNCTION public.app_inbound_tec_participacion_asignable(uuid) FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;
            GRANT EXECUTE ON FUNCTION public.app_inbound_tec_participacion_asignable(uuid) TO cae_app_runtime;

            """.ReplaceLineEndings("\n");

        public const string QuitaFuncionParticipacionAsignable = "DROP FUNCTION public.app_inbound_tec_participacion_asignable(uuid);";

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(FuncionParticipacionAsignable);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(QuitaFuncionParticipacionAsignable);
        }
    }
}