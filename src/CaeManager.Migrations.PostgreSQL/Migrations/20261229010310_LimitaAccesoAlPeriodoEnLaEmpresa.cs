using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>
    /// Una asignación confirmada solo da acceso mientras el Trabajador consta en su Empresa o Subcontrata: desde
    /// <c>FechaAltaEmpresa</c> y hasta <c>FechaBajaEmpresa</c>, las dos inclusive, en días de Madrid. Una fecha vacía no limita. Es
    /// la regla que ya aplican los formularios de Centro (<c>GeneracionFormularioCentroTec</c>).
    /// <para>
    /// Tampoco da acceso, desde el día siguiente, si el Tenant TCE dio de baja la Empresa que emplea al Trabajador o una de las que la
    /// subcontratan en ese contrato. La baja de la Empresa contratista del propio Tenant TEC la comprueba la aplicación.
    /// </para>
    /// <para>
    /// Cambia <c>app_inbound_tce_asignaciones_confirmadas(uuid, uuid, uuid)</c>, de la que salen la portería, «Aptos hoy», la
    /// emisión de la credencial, los permisos de trabajo y las excepciones de acceso. La auxiliar
    /// <c>app_inbound_trabajadores_del_contrato</c> no cambia: los veredictos que lee el Tenant TEC la usan, y antes del primer día
    /// tiene que poder ver lo que el Tenant TCE le rechaza. La salida no depende de la asignación y se sigue admitiendo.
    /// </para>
    /// <para>
    /// <c>CREATE OR REPLACE</c> sobre el texto vigente: conserva <c>SECURITY DEFINER</c>, volatilidad, <c>search_path</c>,
    /// propietario y privilegios; no toca tablas, políticas ni la RLS. La consulta de cupo conserva la lectura anterior. El Down devuelve el texto
    /// de <see cref="AlineaCierreRealLecturasInboundConAptitud"/>.
    /// </para>
    /// </summary>
    public partial class LimitaAccesoAlPeriodoEnLaEmpresa : Migration
    {
        private const string Ancla = "AND (p_trabajador IS NULL OR a.id = p_trabajador)";

        private const string EnSuEmpresa =
            """
            AND EXISTS (SELECT 1 FROM public."Trabajadores" t
                                    WHERE t."TenantId" = v_tec AND t."Id" = a.id
                                      AND (t."FechaAltaEmpresa" IS NULL OR t."FechaAltaEmpresa" <= v_hoy)
                                      AND (t."FechaBajaEmpresa" IS NULL OR v_hoy <= t."FechaBajaEmpresa"))
            """;

        // La Empresa que emplea al Trabajador en el Tenant TEC se reconoce en el Tenant TCE por su CIF, como al contar el límite por
        // subcontratista. Un CIF es de una sola Empresa por Tenant, también dada de baja. Sin coincidencia no hay nada que mirar.
        // Se comprueban ella y, si participa en el contrato como subcontratada, las que están por encima.
        private const string EmpleadoraDeAlta =
            """
            AND NOT EXISTS (
                         WITH RECURSIVE empleadora AS (
                           SELECT s."Id"
                             FROM public."Trabajadores" t
                             JOIN public."Empresas" e ON e."TenantId" = v_tec AND e."Id" = COALESCE(t."EmpresaId", t."SubcontrataId")
                             JOIN public."Empresas" s ON s."TenantId" = v_tce AND s."Cif" = e."Cif"
                            WHERE t."TenantId" = v_tec AND t."Id" = a.id
                         ), cadena AS (
                           SELECT pa."EmpresaContratistaId", pa."ParticipacionPadreId"
                             FROM empleadora m
                             JOIN public."ParticipacionesContratoAcceso" pa
                               ON pa."TenantId" = v_tce AND pa."ContratoAccesoId" = c."Id" AND pa."EmpresaContratistaId" = m."Id"
                            WHERE pa."Estado" = 'Activa' AND NOT pa."EstaEliminado"
                           UNION
                           SELECT padre."EmpresaContratistaId", padre."ParticipacionPadreId"
                             FROM cadena h
                             JOIN public."ParticipacionesContratoAcceso" padre
                               ON padre."TenantId" = v_tce AND padre."Id" = h."ParticipacionPadreId"
                         )
                         SELECT 1 FROM public."Empresas" b
                          WHERE b."TenantId" = v_tce AND b."EstaEliminado"
                            AND (b."EliminadoEnUtc" IS NULL OR (b."EliminadoEnUtc" AT TIME ZONE 'Europe/Madrid')::date < v_hoy)
                            AND b."Id" IN (SELECT m."Id" FROM empleadora m UNION ALL SELECT h."EmpresaContratistaId" FROM cadena h))
            """;

        public static string AsignacionesEnSuEmpresa
        {
            get
            {
                var anterior = AlineaCierreRealLecturasInboundConAptitud.AsignacionesTceAlineada;
                var indice = anterior.IndexOf(Ancla, StringComparison.Ordinal);
                if (indice < 0 || indice != anterior.LastIndexOf(Ancla, StringComparison.Ordinal))
                    throw new InvalidOperationException("Se esperaba un único filtro de Trabajador en la lectura de asignaciones.");
                return anterior.Insert(indice + Ancla.Length,
                    "\n           " + EnSuEmpresa.ReplaceLineEndings("\n") +
                    "\n           " + EmpleadoraDeAlta.ReplaceLineEndings("\n"));
            }
        }

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(PropietarioFuncionesInbound.Comprobar);
            // El despliegue anterior ya cuenta con la función independiente. Nunca sustituirla
            // por la de acceso, ni siquiera si se interrumpió la preparación.
            migrationBuilder.Sql("""
                DO $control$
                BEGIN
                    IF NOT has_function_privilege('cae_app_runtime',
                        'public.app_inbound_tce_asignaciones_confirmadas_para_cupo(uuid,uuid,uuid)', 'EXECUTE') THEN
                        RAISE EXCEPTION 'Falta la lectura de cupo del despliegue anterior.';
                    END IF;
                END
                $control$;
                """);
            migrationBuilder.Sql(AsignacionesEnSuEmpresa);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(AlineaCierreRealLecturasInboundConAptitud.AsignacionesTceAlineada);
        }
    }
}
