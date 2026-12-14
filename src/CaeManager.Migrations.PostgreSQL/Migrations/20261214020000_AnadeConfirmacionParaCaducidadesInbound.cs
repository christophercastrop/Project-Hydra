using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    public partial class AnadeConfirmacionParaCaducidadesInbound : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                CREATE FUNCTION public.app_inbound_evidencia_confirmada_para_caducidades(p_evidencia uuid)
                    RETURNS boolean
                    LANGUAGE plpgsql STABLE SECURITY DEFINER
                    SET search_path TO 'pg_catalog', 'pg_temp'
                    AS $$
                DECLARE
                    v_tce uuid;
                    v_ahora timestamptz := pg_catalog.statement_timestamp();
                    v_hoy date := (v_ahora AT TIME ZONE 'Europe/Madrid')::date;
                BEGIN
                    IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles
                                    WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                        RAISE EXCEPTION 'El rol % no evita la RLS y no puede comprobar la asignación en el Tenant propietario del Trabajador.', current_user;
                    END IF;

                    -- El sexto campo firmado distingue el ámbito explícito del arranque y del sellado.
                    SELECT tenant_id INTO v_tce FROM public.app_contexto_validado()
                     WHERE valido AND usuario_id IS NULL
                       AND pg_catalog.split_part(pg_catalog.current_setting('app.contexto', true), '|', 6) = 'ambito';
                    IF v_tce IS NULL THEN
                        RAISE EXCEPTION 'Se requiere un ámbito firmado sin usuario y con Tenant TCE explícito.' USING ERRCODE = '42501';
                    END IF;

                    RETURN EXISTS (
                        SELECT 1
                          FROM public."EvidenciasInbound" e
                          JOIN public."ContratosAcceso" c ON c."TenantId" = e."TenantId" AND c."Id" = e."ContratoAccesoId"
                          JOIN public."Centros" ce ON ce."TenantId" = c."TenantId" AND ce."Id" = c."CentroId"
                          JOIN public."ParticipacionesContratoAcceso" pa
                            ON pa."TenantId" = c."TenantId" AND pa."ContratoAccesoId" = c."Id"
                           AND pa."TenantContratistaId" = e."TenantOrigenId"
                         WHERE e."TenantId" = v_tce AND e."Id" = p_evidencia AND NOT e."EstaEliminado"
                           AND e."TrabajadorOrigenId" IS NOT NULL
                           AND NOT c."EstaEliminado" AND c."Estado" = 'Activo' AND NOT ce."EstaEliminado"
                           AND c."FechaInicio" <= v_hoy
                           AND (c."FechaFin" IS NULL OR v_hoy <= c."FechaFin")
                           AND (c."FechaCierreReal" IS NULL OR v_hoy <= c."FechaCierreReal")
                           AND NOT pa."EstaEliminado" AND pa."FechaAlta" <= v_hoy
                           AND (pa."Estado" = 'Activa' OR (pa."Estado" = 'Retirada' AND v_hoy < pa."FechaRetirada"))
                           AND EXISTS (SELECT 1 FROM public."ConfiguracionesInboundTenant" cfg
                                        WHERE cfg."TenantId" = v_tce AND NOT cfg."EstaEliminado"
                                          AND cfg."ModoDocumentoCaducado" IN ('Activa', 'SoloProponer'))
                           AND EXISTS (SELECT 1 FROM public."ProductosContratados" pc
                                        WHERE pc."TenantId" = v_tce AND pc."Linea" = 'Inbound'
                                          AND pc."Estado" = 'Vigente' AND NOT pc."EstaEliminado"
                                          AND pc."VigenteDesdeUtc" <= v_ahora)
                           AND e."TrabajadorOrigenId" IN (
                               SELECT a.id FROM public.app_inbound_trabajadores_del_contrato(
                                   e."TenantOrigenId", v_tce, c."Id", c."CentroId") a(id)));
                END;
                $$;
                REVOKE ALL ON FUNCTION public.app_inbound_evidencia_confirmada_para_caducidades(uuid) FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;
                GRANT EXECUTE ON FUNCTION public.app_inbound_evidencia_confirmada_para_caducidades(uuid) TO cae_app_runtime;
                """);
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP FUNCTION IF EXISTS public.app_inbound_evidencia_confirmada_para_caducidades(uuid);");
        }
    }
}
