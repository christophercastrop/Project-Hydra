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
    /// Añade <c>app_inbound_tec_participacion_asignable()</c>, <c>SECURITY DEFINER</c> con el contrato de
    /// <c>app_inbound_tec_participacion_vigente()</c>: la guardia de FalloCerradoLecturaInbound justo tras el BEGIN, la del
    /// contexto firmado (42501), el Tenant TEC del contexto y nunca de un parámetro, <c>search_path</c> fijo, <c>REVOKE</c> a
    /// <c>PUBLIC</c> y a los otros dos roles de aplicación y <c>EXECUTE</c> solo para <c>cae_app_runtime</c>, porque nace con su
    /// consumidor (<c>LectorContratosVinculadosTecEnBase.ContratosAsignablesAsync</c>, que usan los dos Commands de asignar).
    /// Devuelve solo el id de los contratos vinculados (mismo <c>WHERE</c> que las otras dos, línea Inbound del Tenant TCE
    /// incluida) que hoy admiten asignaciones (CONTRATO de la coordinadora, 2026-12-10):
    /// <list type="bullet">
    /// <item>el contrato no está en un estado terminal: Pendiente de confirmar, Activo o Suspendido, y sin cierre real;</item>
    /// <item>el Tenant TEC del contexto tiene en él una Participación Activa, no eliminada (ni Retirada ni Anulada);</item>
    /// <item>sin mirar fechas: se asigna también a un contrato aceptado que aún no ha empezado, y a uno Pendiente de confirmar
    /// (la asignación queda lista si se acepta; dar lectura lo sigue decidiendo <c>app_inbound_tenant_contratista_del_contrato</c>).</item>
    /// </list>
    /// Nada de la Participación, de sus Empresas ni de quién la retiró sale de la función.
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
            CREATE FUNCTION public.app_inbound_tec_participacion_asignable()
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
                RETURN QUERY
                    SELECT c."Id"
                      FROM public."ContratosAcceso" c
                     WHERE c."TenantContratistaId" = v_tec
                       AND c."TenantId" <> v_tec
                       AND NOT c."EstaEliminado"
                       AND c."Estado" IN ('PendienteDeConfirmar', 'Activo', 'Suspendido')
                       AND c."FechaCierreReal" IS NULL
                       AND EXISTS (SELECT 1 FROM public."ParticipacionesContratoAcceso" pa
                                    WHERE pa."TenantId" = c."TenantId" AND pa."ContratoAccesoId" = c."Id"
                                      AND pa."TenantContratistaId" = v_tec
                                      AND NOT pa."EstaEliminado"
                                      AND pa."Estado" = 'Activa')
                       AND EXISTS (SELECT 1 FROM public."ProductosContratados" pc
                                    WHERE pc."TenantId" = c."TenantId" AND pc."Linea" = 'Inbound'
                                      AND pc."Estado" = 'Vigente' AND NOT pc."EstaEliminado"
                                      AND pc."VigenteDesdeUtc" <= pg_catalog.clock_timestamp())
                     ORDER BY c."TenantId", c."FechaInicio", c."Id";
            END;
            $$;
            REVOKE ALL ON FUNCTION public.app_inbound_tec_participacion_asignable() FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;
            GRANT EXECUTE ON FUNCTION public.app_inbound_tec_participacion_asignable() TO cae_app_runtime;

            """.ReplaceLineEndings("\n");

        public const string QuitaFuncionParticipacionAsignable = "DROP FUNCTION public.app_inbound_tec_participacion_asignable();";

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
