using System;
using Microsoft.EntityFrameworkCore.Migrations;

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>
    /// Proyección de asignaciones individuales confirmadas y vigentes para el Tenant TCE del contexto firmado.
    /// El carné del Tenant TEC usa el mismo predicado antes de agrupar por Centro.
    /// Sin la línea Inbound vigente del Tenant TCE devuelve una lista vacía, sin lanzar, para que la portería falle cerrada.
    /// STABLE y no VOLATILE: no escribe traza y compara con <c>now()</c>, no con <c>clock_timestamp()</c>.
    /// </summary>
    public partial class AnadeAsignacionConfirmadaParaTce : Migration
    {
        public static readonly string CreaLecturaTce =
            $$"""
            CREATE FUNCTION public.app_inbound_tce_asignaciones_confirmadas(p_tec uuid, p_centro uuid, p_trabajador uuid)
                RETURNS TABLE("TrabajadorId" uuid, "ContratoAccesoId" uuid, "CentroId" uuid)
                LANGUAGE plpgsql STABLE SECURITY DEFINER
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
            DECLARE
                v_tce uuid;
                v_tec uuid := p_tec;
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

                RETURN QUERY
                    SELECT a.id, c."Id", c."CentroId"
                      FROM public."ContratosAcceso" c
                      CROSS JOIN LATERAL public.app_inbound_trabajadores_del_contrato(v_tec, v_tce, c."Id", c."CentroId") a(id)
                     WHERE c."TenantId" = v_tce
                       AND NOT c."EstaEliminado"
                       AND c."Estado" IN ('Activo', 'Finalizado')
                       AND c."FechaInicio" <= v_hoy
                       AND (c."FechaFin" IS NULL OR v_hoy <= c."FechaFin")
                       AND (c."FechaCierreReal" IS NULL OR v_hoy <= c."FechaCierreReal")
                       AND (p_centro IS NULL OR c."CentroId" = p_centro)
                       AND (p_trabajador IS NULL OR a.id = p_trabajador)
                       AND EXISTS (SELECT 1 FROM public."ProductosContratados" pc
                                    WHERE pc."TenantId" = v_tce AND pc."Linea" = 'Inbound'
                                      AND pc."Estado" = 'Vigente' AND NOT pc."EstaEliminado"
                                      AND pc."VigenteDesdeUtc" <= pg_catalog.now())
                       AND {{LecturaInboundPorParticipacion.ParticipacionVigenteDelTenantTec}};
            END;
            $$;
            REVOKE ALL ON FUNCTION public.app_inbound_tce_asignaciones_confirmadas(uuid, uuid, uuid) FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;
            GRANT EXECUTE ON FUNCTION public.app_inbound_tce_asignaciones_confirmadas(uuid, uuid, uuid) TO cae_app_runtime;
            """;

        private const string Ancla = """AND EXISTS (SELECT 1 FROM public."EvidenciasInbound" e""";
        private const string AsignacionAntesDeAgrupar =
            """
            AND v."TrabajadorOrigenId" IN (
                           SELECT a.id FROM public.app_inbound_trabajadores_del_contrato(v_tec, c."TenantId", c."Id", c."CentroId") a(id))
            """;

        /// <summary>
        /// <c>app_inbound_tec_credenciales()</c> tal como la deja esta migración (<c>CREATE OR REPLACE</c>, sin privilegios):
        /// el texto al que vuelve el Down de <c>AlineaCierreRealLecturasInboundConAptitud</c>.
        /// </summary>
        public static string CredencialesConAsignacion
        {
            get
            {
                var anterior = EndureceFuncionesDefinerInbound.CredencialesEndurecida;
                var indice = anterior.IndexOf(Ancla, StringComparison.Ordinal);
                if (indice < 0 || indice != anterior.LastIndexOf(Ancla, StringComparison.Ordinal))
                    throw new InvalidOperationException("Se esperaba un único filtro de evidencias antes de agrupar las credenciales.");
                return anterior.Insert(indice, AsignacionAntesDeAgrupar.ReplaceLineEndings("\n") + "\n           ");
            }
        }

        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(CreaLecturaTce);
            migrationBuilder.Sql(CredencialesConAsignacion);
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(EndureceFuncionesDefinerInbound.CredencialesEndurecida);
            migrationBuilder.Sql("DROP FUNCTION IF EXISTS public.app_inbound_tce_asignaciones_confirmadas(uuid, uuid, uuid);");
        }
    }
}
