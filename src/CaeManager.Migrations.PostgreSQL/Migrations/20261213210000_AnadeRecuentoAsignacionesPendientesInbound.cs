using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    public partial class AnadeRecuentoAsignacionesPendientesInbound : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // El mismo propietario que la v2, creado por el migrador. DN-c protege la entrega de datos
            // individuales. Aquí, como en el cupo, solo sale una cifra, sin desglose ni reserva de lectura.
            migrationBuilder.Sql("""
                DO $propietario$
                BEGIN
                    IF NOT EXISTS (
                        SELECT 1 FROM pg_catalog.pg_proc
                         WHERE oid = 'public.app_inbound_tce_asignaciones_del_contrato_v2(uuid,uuid)'::regprocedure
                           AND pg_catalog.pg_get_userbyid(proowner) = current_user) THEN
                        RAISE EXCEPTION 'El recuento debe crearlo el mismo propietario que la lectura de asignaciones Inbound.';
                    END IF;
                END;
                $propietario$;

                CREATE FUNCTION public.app_inbound_tce_asignaciones_pendientes(p_contratos uuid[])
                    RETURNS integer
                    LANGUAGE plpgsql STABLE SECURITY DEFINER
                    SET search_path TO 'pg_catalog', 'pg_temp'
                    AS $$
                DECLARE
                    v_tce uuid;
                    v_hoy date;
                BEGIN
                    IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles
                                    WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                        RAISE EXCEPTION 'El rol % no evita la RLS: no puede comprobar las asignaciones del Tenant propietario.', current_user;
                    END IF;
                    IF NOT COALESCE(public.app_ctx_valido(), false) OR public.app_ctx_tenant_id() IS NULL OR public.app_ctx_usuario_id() IS NULL THEN
                        RAISE EXCEPTION 'Sin contexto firmado con Tenant y usuario: no se lee nada de otro Tenant.' USING ERRCODE = '42501';
                    END IF;
                    IF pg_catalog.current_setting('transaction_isolation') <> 'read committed' THEN
                        RAISE EXCEPTION 'El recuento de asignaciones Inbound solo se ejecuta en READ COMMITTED.' USING ERRCODE = '25000';
                    END IF;

                    v_tce := public.app_ctx_tenant_id();
                    v_hoy := (pg_catalog.clock_timestamp() AT TIME ZONE 'Europe/Madrid')::date;
                    RETURN (
                        SELECT count(*)::integer
                          FROM public."ContratosAcceso" c
                          JOIN public."AsignacionesTrabajadorContratoAcceso" a
                            ON a."TenantTceId" = c."TenantId" AND a."ContratoAccesoId" = c."Id"
                           AND a."CentroId" = c."CentroId" AND a."TenantId" = c."TenantContratistaId"
                          JOIN public."Trabajadores" t ON t."TenantId" = a."TenantId" AND t."Id" = a."TrabajadorId"
                         WHERE c."TenantId" = v_tce AND c."Id" = ANY(p_contratos)
                           AND c."Estado" = 'Activo' AND c."FechaCierreReal" IS NULL AND c."TenantContratistaId" <> v_tce
                           AND a."Estado" = 'PendienteDeConfirmar' AND a."RetiradaEnUtc" IS NULL
                           AND NOT t."EstaEliminado" AND t."AnonimizadoEnUtc" IS NULL
                           AND EXISTS (SELECT 1 FROM public.app_inbound_lectura_del_contrato(v_tce, c."Id", v_hoy) l
                                        WHERE l.tenant_contratista = c."TenantContratistaId" AND l.centro_id = c."CentroId"));
                END;
                $$;
                REVOKE ALL ON FUNCTION public.app_inbound_tce_asignaciones_pendientes(uuid[]) FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;
                GRANT EXECUTE ON FUNCTION public.app_inbound_tce_asignaciones_pendientes(uuid[]) TO cae_app_runtime;
                """);
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP FUNCTION IF EXISTS public.app_inbound_tce_asignaciones_pendientes(uuid[]);");
        }
    }
}
