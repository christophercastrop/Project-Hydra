using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>
    /// «Quién lee mis documentos» (B-09b) con el criterio de la lectura efectiva (auditoría de corrección, hallazgo 11): la
    /// pantalla del Tenant TEC daba un contrato por «en vigor» mirando solo el contrato, mientras que la lectura del Tenant TCE
    /// (<c>app_inbound_tenant_contratista_del_contrato</c>, <see cref="LecturaInboundPorParticipacion"/>) exige además una
    /// Participación vigente vinculada a un único Tenant TEC. Retirada la Participación de la Empresa contratista vinculada, la
    /// base dejaba de dar lectura y el panel seguía diciendo «Lee» y contando sus Trabajadores asignados.
    /// <para>
    /// Añade <c>app_inbound_tec_participacion_vigente()</c>, <c>SECURITY DEFINER</c> con el contrato de
    /// <c>app_inbound_tec_contratos_vinculados()</c>: la guardia de FalloCerradoLecturaInbound justo tras el BEGIN, la del
    /// contexto firmado (42501), el Tenant TEC del contexto y nunca de un parámetro, <c>search_path</c> fijo, <c>REVOKE</c> a
    /// <c>PUBLIC</c> y a los otros dos roles de aplicación y <c>EXECUTE</c> solo para <c>cae_app_runtime</c>, porque nace con su
    /// consumidor (<c>LectorContratosVinculadosTecEnBase</c>, que usa <c>ObtenerQuienLeeQuery</c>). Lista los mismos contratos
    /// que <c>app_inbound_tec_contratos_vinculados()</c> (mismo <c>WHERE</c>, línea Inbound del Tenant TCE incluida) y, por cada
    /// uno, si hoy da al Tenant TCE lectura de los documentos del Tenant TEC del contexto: que la auxiliar devuelva ese Tenant
    /// TEC. La auxiliar se llama y no se
    /// copia, así que el predicado (gate D10 del contrato, Participación empezada y Activa o Retirada antes de su fecha,
    /// vínculo a un único Tenant TEC y línea Inbound) es por construcción el de la lectura. Solo devuelve el id del contrato y
    /// un booleano: nada de la Participación, de sus Empresas ni de quién la retiró.
    /// </para>
    /// <para>
    /// Fuera de esta migración: <c>app_inbound_tec_contratos_vinculados()</c> no cambia. La ranura anterior del relevo
    /// azul/verde la usa con su forma actual, y el vínculo histórico del contrato (que el panel enseña aunque ya no dé lectura)
    /// sigue saliendo de ella.
    /// </para>
    /// <para>
    /// Compatibilidad: aditiva. La ranura anterior no llama a la función nueva. El Down la borra.
    /// </para>
    /// </summary>
    public partial class AnadeParticipacionVigenteContratosTec : Migration
    {
        public static readonly string FuncionParticipacionVigente =
            """
            CREATE FUNCTION public.app_inbound_tec_participacion_vigente()
                RETURNS TABLE("ContratoAccesoId" uuid, "ParticipacionVigente" boolean)
                LANGUAGE plpgsql VOLATILE SECURITY DEFINER
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
            #variable_conflict use_column
            DECLARE
                v_tec uuid;
                v_hoy date;
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles
                                WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                    RAISE EXCEPTION 'El rol % no evita la RLS: la lectura Inbound no puede comprobar los datos del Tenant propietario', current_user;
                END IF;
                IF NOT COALESCE(public.app_ctx_valido(), false) OR public.app_ctx_tenant_id() IS NULL OR public.app_ctx_usuario_id() IS NULL THEN
                    RAISE EXCEPTION 'Sin contexto firmado con Tenant y usuario: no se lee nada de otro Tenant.' USING ERRCODE = '42501';
                END IF;
                v_tec := public.app_ctx_tenant_id();
                v_hoy := (pg_catalog.now() AT TIME ZONE 'Europe/Madrid')::date;
                RETURN QUERY
                    SELECT c."Id",
                           COALESCE(public.app_inbound_tenant_contratista_del_contrato(c."TenantId", c."Id", v_hoy) = v_tec, false)
                      FROM public."ContratosAcceso" c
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
            REVOKE ALL ON FUNCTION public.app_inbound_tec_participacion_vigente() FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;
            GRANT EXECUTE ON FUNCTION public.app_inbound_tec_participacion_vigente() TO cae_app_runtime;

            """.ReplaceLineEndings("\n");

        public const string QuitaFuncionParticipacionVigente = "DROP FUNCTION public.app_inbound_tec_participacion_vigente();";

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(FuncionParticipacionVigente);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(QuitaFuncionParticipacionVigente);
        }
    }
}
