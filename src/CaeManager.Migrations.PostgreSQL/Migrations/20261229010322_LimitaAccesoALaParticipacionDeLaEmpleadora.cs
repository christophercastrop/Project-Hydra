using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>
    /// Una asignación confirmada no da acceso por un contrato si la Empresa que emplea al Trabajador se retiró de ese contrato y no
    /// ha vuelto a entrar, aunque lo gestione el Tenant TEC de otra Empresa contratista que sigue en él (DECISION_LOG 2026-12-27). El
    /// día de la retirada ya no cuenta (D3), y una vuelta con alta futura da acceso desde esa fecha.
    /// <para>
    /// La empleadora se reconoce por el CIF, como en <see cref="LimitaAccesoAlPeriodoEnLaEmpresa"/>. Sin coincidencia de CIF, o si esa
    /// Empresa nunca estuvo en el contrato (o solo tiene Participaciones anuladas, eliminadas o futuras), la asignación da acceso como
    /// hasta ahora. No hace falta mirar a quien la subcontrata: una Participación no se retira mientras tenga otras activas por debajo.
    /// </para>
    /// <para>
    /// Cambia <c>app_inbound_tce_asignaciones_confirmadas(uuid, uuid, uuid)</c>, de la que salen la portería, «Aptos hoy», la emisión de
    /// la credencial, los permisos de trabajo y las excepciones de acceso. La auxiliar <c>app_inbound_trabajadores_del_contrato</c> no
    /// cambia: los veredictos que lee el Tenant TEC la usan. La salida no depende de la asignación y se sigue admitiendo; las
    /// entradas abiertas no se cierran.
    /// </para>
    /// <para>
    /// El carné que lee el Tenant TEC, <c>app_inbound_tec_credenciales()</c>, aplica el mismo filtro: no ofrece un Centro por un contrato
    /// que la portería no admite. Parte del texto de <see cref="ContrastaIdentidadCredencialAcceso"/>.
    /// </para>
    /// <para>
    /// <c>app_inbound_tce_acceso_por_participacion(uuid, uuid)</c> dice, antes de retirar una Participación, qué asignaciones dejarían de
    /// dar acceso por ese contrato. Solo lee contratos del Tenant del contexto firmado.
    /// </para>
    /// <para>
    /// <c>CREATE OR REPLACE</c> sobre el texto vigente: conserva <c>SECURITY DEFINER</c>, volatilidad, <c>search_path</c>, propietario y
    /// privilegios; no toca tablas, políticas ni la RLS. Compatible con la ranura anterior. El Down devuelve los textos de
    /// <see cref="LimitaAccesoAlPeriodoEnLaEmpresa"/> y <see cref="ContrastaIdentidadCredencialAcceso"/>, y con ellos el acceso de quien esta migración dejó fuera.
    /// </para>
    /// </summary>
    public partial class LimitaAccesoALaParticipacionDeLaEmpleadora : Migration
    {
        // Se reutiliza el SQL del carné vigente sin modificar la migración ya publicada.
        private static string CredencialesAnteriores =>
            ((Microsoft.EntityFrameworkCore.Migrations.Operations.SqlOperation)
                new ContrastaIdentidadCredencialAcceso().UpOperations[0]).Sql;

        private const string Ancla = "AND (p_trabajador IS NULL OR a.id = p_trabajador)";

        private const string AnclaCarne =
            "SELECT a.id FROM public.app_inbound_trabajadores_del_contrato(v_tec, c.\"TenantId\", c.\"Id\", c.\"CentroId\") a(id))";

        // La Empresa del Tenant TCE que emplea al Trabajador del Tenant TEC v_tec.
        private static string Empleadora(string tce, string trabajador) =>
            $"""
            SELECT s."Id"
                                             FROM public."Trabajadores" t
                                             JOIN public."Empresas" e ON e."TenantId" = v_tec AND e."Id" = COALESCE(t."EmpresaId", t."SubcontrataId")
                                             JOIN public."Empresas" s ON s."TenantId" = {tce} AND s."Cif" = e."Cif"
                                            WHERE t."TenantId" = v_tec AND t."Id" = {trabajador}
            """;

        // Hay alguna Participación suya retirada en este contrato y ninguna vigente hoy.
        private static string EmpleadoraEnElContrato(string tce, string trabajador) =>
            $"""
            AND NOT COALESCE((
                         SELECT pg_catalog.bool_or(pa."Estado" = 'Retirada')
                                AND NOT pg_catalog.bool_or(pa."FechaAlta" <= v_hoy
                                      AND (pa."Estado" = 'Activa' OR (pa."Estado" = 'Retirada' AND v_hoy < pa."FechaRetirada")))
                           FROM public."ParticipacionesContratoAcceso" pa
                          WHERE pa."TenantId" = {tce} AND pa."ContratoAccesoId" = c."Id" AND NOT pa."EstaEliminado"
                            AND pa."EmpresaContratistaId" IN ({Empleadora(tce, trabajador)})), false)
            """;

        public static string AsignacionesConEmpleadoraEnElContrato =>
            Anadir(LimitaAccesoAlPeriodoEnLaEmpresa.AsignacionesEnSuEmpresa, Ancla, EmpleadoraEnElContrato("v_tce", "a.id"));

        public static string CredencialesConEmpleadoraEnElContrato =>
            Anadir(CredencialesAnteriores.ReplaceLineEndings("\n"), AnclaCarne,
                EmpleadoraEnElContrato("c.\"TenantId\"", "v.\"TrabajadorOrigenId\""));

        private static string Anadir(string anterior, string ancla, string filtro)
        {
            var indice = anterior.IndexOf(ancla, StringComparison.Ordinal);
            if (indice < 0 || indice != anterior.LastIndexOf(ancla, StringComparison.Ordinal))
                throw new InvalidOperationException("Se esperaba un único filtro de Trabajador: " + ancla);
            return anterior.Insert(indice + ancla.Length, "\n           " + filtro.ReplaceLineEndings("\n"));
        }

        // Las asignaciones que hoy dan acceso por el contrato y dejarían de darlo sin la Participación: las de la gente de su Empresa y,
        // si es la única vigente de su Tenant TEC en el contrato, todas las de ese Tenant.
        public static readonly string FuncionAccesoPorParticipacion =
            $$"""
            CREATE FUNCTION public.app_inbound_tce_acceso_por_participacion(p_contrato uuid, p_participacion uuid)
                RETURNS TABLE("TenantOrigenId" uuid, "TrabajadorId" uuid)
                LANGUAGE plpgsql STABLE SECURITY DEFINER
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
            DECLARE
                v_tce uuid;
                v_tec uuid;
                v_centro uuid;
                v_empresa uuid;
                v_hoy date := (pg_catalog.now() AT TIME ZONE 'Europe/Madrid')::date;
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles
                                WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                    RAISE EXCEPTION 'El rol % no evita la RLS: la lectura Inbound no puede comprobar los datos del Tenant propietario', current_user;
                END IF;
                IF NOT COALESCE(public.app_ctx_valido(), false) OR public.app_ctx_tenant_id() IS NULL OR public.app_ctx_usuario_id() IS NULL THEN
                    RAISE EXCEPTION 'Sin contexto firmado con Tenant y usuario: no se lee nada de otro Tenant.' USING ERRCODE = '42501';
                END IF;
                v_tce := public.app_ctx_tenant_id();

                SELECT c."CentroId", p."EmpresaContratistaId" INTO v_centro, v_empresa
                  FROM public."ContratosAcceso" c
                  JOIN public."ParticipacionesContratoAcceso" p ON p."TenantId" = c."TenantId" AND p."ContratoAccesoId" = c."Id"
                 WHERE c."TenantId" = v_tce AND c."Id" = p_contrato AND NOT c."EstaEliminado"
                   AND p."Id" = p_participacion AND NOT p."EstaEliminado" AND p."Estado" = 'Activa';
                IF NOT FOUND THEN
                    RETURN;
                END IF;

                FOR v_tec IN
                    SELECT DISTINCT pa."TenantContratistaId" FROM public."ParticipacionesContratoAcceso" pa
                     WHERE pa."TenantId" = v_tce AND pa."ContratoAccesoId" = p_contrato AND NOT pa."EstaEliminado"
                       AND pa."TenantContratistaId" IS NOT NULL
                LOOP
                    RETURN QUERY
                        SELECT v_tec, a.id
                          FROM public.app_inbound_tce_asignaciones_confirmadas(v_tec, v_centro, NULL) a(id, contrato, centro)
                         WHERE a.contrato = p_contrato
                           AND (v_empresa IN ({{Empleadora("v_tce", "a.id")}})
                                OR NOT EXISTS (SELECT 1 FROM public."ParticipacionesContratoAcceso" otra
                                                WHERE otra."TenantId" = v_tce AND otra."ContratoAccesoId" = p_contrato
                                                  AND otra."TenantContratistaId" = v_tec AND otra."Id" <> p_participacion
                                                  AND NOT otra."EstaEliminado" AND otra."FechaAlta" <= v_hoy
                                                  AND (otra."Estado" = 'Activa'
                                                       OR (otra."Estado" = 'Retirada' AND v_hoy < otra."FechaRetirada"))));
                END LOOP;
            END;
            $$;
            REVOKE ALL ON FUNCTION public.app_inbound_tce_acceso_por_participacion(uuid, uuid) FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;
            GRANT EXECUTE ON FUNCTION public.app_inbound_tce_acceso_por_participacion(uuid, uuid) TO cae_app_runtime;
            """.ReplaceLineEndings("\n");

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(PropietarioFuncionesInbound.Comprobar);
            migrationBuilder.Sql(AsignacionesConEmpleadoraEnElContrato);
            migrationBuilder.Sql(FuncionAccesoPorParticipacion);
            migrationBuilder.Sql(CredencialesConEmpleadoraEnElContrato);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP FUNCTION public.app_inbound_tce_acceso_por_participacion(uuid, uuid);");
            migrationBuilder.Sql(LimitaAccesoAlPeriodoEnLaEmpresa.AsignacionesEnSuEmpresa);
            migrationBuilder.Sql(CredencialesAnteriores);
        }
    }
}
