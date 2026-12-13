using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    public partial class AnadeComprobacionAsignadoAlContratoInbound : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // C-2. FOR SHARE espera una retirada o un rechazo en curso y vuelve a comprobar la fila actualizada.
            // Si gana el marcado, el UPDATE espera al fin de su transacción. Tras la espera se vuelve a evaluar C1-C3
            // con una instantánea nueva. Ni la revocación del consentimiento ni la baja del Trabajador se serializan
            // con el marcado: solo se bloquea la fila de la asignación en esta función.
            migrationBuilder.Sql("""
                CREATE FUNCTION public.app_inbound_tce_trabajador_asignado(p_contrato uuid, p_trabajador uuid)
                    RETURNS boolean
                    LANGUAGE plpgsql VOLATILE SECURITY DEFINER
                    SET search_path TO 'pg_catalog', 'pg_temp'
                    AS $$
                DECLARE
                    v_tce uuid;
                    v_tec uuid;
                    v_centro uuid;
                BEGIN
                    IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles
                                    WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                        RAISE EXCEPTION 'El rol % no evita la RLS: la lectura Inbound no puede comprobar los datos del Tenant propietario', current_user;
                    END IF;
                    IF NOT COALESCE(public.app_ctx_valido(), false) OR public.app_ctx_tenant_id() IS NULL OR public.app_ctx_usuario_id() IS NULL THEN
                        RAISE EXCEPTION 'Sin contexto firmado con Tenant y usuario: no se lee nada de otro Tenant.' USING ERRCODE = '42501';
                    END IF;
                    IF pg_catalog.current_setting('transaction_isolation') <> 'read committed' THEN
                        RAISE EXCEPTION 'La comprobación de asignaciones Inbound solo se ejecuta en READ COMMITTED.' USING ERRCODE = '25000';
                    END IF;
                    v_tce := public.app_ctx_tenant_id();
                    SELECT a."TenantId", a."CentroId" INTO v_tec, v_centro
                      FROM public.app_inbound_lectura_del_contrato(v_tce, p_contrato, (pg_catalog.clock_timestamp() AT TIME ZONE 'Europe/Madrid')::date) l
                      JOIN public."AsignacionesTrabajadorContratoAcceso" a
                        ON a."TenantId" = l.tenant_contratista AND a."CentroId" = l.centro_id
                     WHERE a."TenantTceId" = v_tce AND a."ContratoAccesoId" = p_contrato
                       AND a."TrabajadorId" = p_trabajador AND a."RetiradaEnUtc" IS NULL
                       AND a."Estado" IN ('PendienteDeConfirmar', 'Confirmada')
                       FOR SHARE OF a;
                    IF NOT FOUND THEN
                        RETURN false;
                    END IF;
                    RETURN EXISTS (
                        SELECT 1
                          FROM public.app_inbound_lectura_del_contrato(v_tce, p_contrato, (pg_catalog.clock_timestamp() AT TIME ZONE 'Europe/Madrid')::date) l
                          JOIN public."Trabajadores" t ON t."TenantId" = l.tenant_contratista AND t."Id" = p_trabajador
                         WHERE l.tenant_contratista = v_tec AND l.centro_id = v_centro
                           AND NOT t."EstaEliminado" AND t."AnonimizadoEnUtc" IS NULL);
                END;
                $$;
                REVOKE ALL ON FUNCTION public.app_inbound_tce_trabajador_asignado(uuid, uuid) FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;
                GRANT EXECUTE ON FUNCTION public.app_inbound_tce_trabajador_asignado(uuid, uuid) TO cae_app_runtime;
                """);
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP FUNCTION IF EXISTS public.app_inbound_tce_trabajador_asignado(uuid, uuid);");
        }
    }
}
