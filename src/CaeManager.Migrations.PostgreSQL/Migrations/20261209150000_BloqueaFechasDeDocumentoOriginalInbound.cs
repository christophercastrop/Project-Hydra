using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations;

public partial class BloqueaFechasDeDocumentoOriginalInbound : Migration
{
    // Los mismos filtros documentales del listado, acotados a la fila que va a respaldar el veredicto.
    private const string DocumentoAutorizado =
        """
        FROM public."Documentos" d
        JOIN public."TiposDocumento" td ON td."TenantId" = d."TenantId" AND td."Id" = d."TipoDocumentoId"
        WHERE d."TenantId" = v_lec.tenant_contratista
          AND d."Id" = p_documento
          AND EXISTS (
              SELECT 1
              FROM public.app_inbound_lectura_del_contrato(v_lector, p_contrato, v_hoy) l
              WHERE l.tenant_contratista = v_lec.tenant_contratista
                AND l.consentimiento_id = v_lec.consentimiento_id
                AND l.centro_id = v_lec.centro_id)
          AND d."Id" IN (SELECT public.app_inbound_documentos_del_contrato(
                              v_lec.tenant_contratista, v_lector, p_contrato, v_lec.centro_id))
        """;

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // Como el listado, la crea el propietario de las migraciones. La aplicación decide la Asignación de Cartera.
        migrationBuilder.Sql($"""
            CREATE FUNCTION public.app_inbound_bloquear_fechas_documento(p_contrato uuid, p_documento uuid)
                RETURNS TABLE("FechaEmision" date, "FechaVencimiento" date, "Version" uuid)
                LANGUAGE plpgsql SECURITY DEFINER
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
            #variable_conflict use_column
            DECLARE
                v_lector uuid;
                v_hoy date;
                v_lec record;
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles
                                WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                    RAISE EXCEPTION 'El rol % no evita la RLS: la lectura Inbound no puede comprobar los datos del Tenant propietario', current_user;
                END IF;
                IF NOT COALESCE(public.app_ctx_valido(), false) OR public.app_ctx_tenant_id() IS NULL OR public.app_ctx_usuario_id() IS NULL THEN
                    RAISE EXCEPTION 'Sin contexto firmado con Tenant y usuario: no se lee nada de otro Tenant.' USING ERRCODE = '42501';
                END IF;
                v_lector := public.app_ctx_tenant_id();
                v_hoy := (pg_catalog.now() AT TIME ZONE 'Europe/Madrid')::date;
                SELECT * INTO v_lec FROM public.app_inbound_lectura_del_contrato(v_lector, p_contrato, v_hoy);
                IF NOT FOUND THEN
                    RETURN;
                END IF;

                PERFORM 1
                {DocumentoAutorizado}
                FOR UPDATE OF d;
                IF NOT FOUND THEN
                    RETURN;
                END IF;

                -- Después de una espera, la nueva sentencia ve también las bajas y revocaciones confirmadas.
                RETURN QUERY SELECT d."FechaEmision", d."FechaVencimiento", d."Version"
                {DocumentoAutorizado};
            END;
            $$;

            REVOKE ALL ON FUNCTION public.app_inbound_bloquear_fechas_documento(uuid, uuid) FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;
            GRANT EXECUTE ON FUNCTION public.app_inbound_bloquear_fechas_documento(uuid, uuid) TO cae_app_runtime;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("DROP FUNCTION public.app_inbound_bloquear_fechas_documento(uuid, uuid);");
}
