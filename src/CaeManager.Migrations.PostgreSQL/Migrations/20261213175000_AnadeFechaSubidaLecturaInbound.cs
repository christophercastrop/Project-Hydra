using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations;

public partial class AnadeFechaSubidaLecturaInbound : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql(Definicion(conFecha: true));

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql(Definicion(conFecha: false));

    // Se conserva el cuerpo de AnadeAsignacionYCorteLecturaInbound, incluida la guarda literal con LF.
    private static string Definicion(bool conFecha)
    {
        var columna = conFecha ? ", \"SubidoUtc\" timestamptz" : string.Empty;
        var expresion = conFecha ? ", d.\"CreadoEnUtc\"" : string.Empty;
        return $$"""
            DO $migracion$
            DECLARE
                v_propietario name;
            BEGIN
                SELECT pg_catalog.pg_get_userbyid(p.proowner) INTO STRICT v_propietario
                  FROM pg_catalog.pg_proc p
                 WHERE p.oid = 'public.app_inbound_documentos_autorizados(uuid)'::regprocedure;

                DROP FUNCTION public.app_inbound_documentos_autorizados(uuid);
                CREATE FUNCTION public.app_inbound_documentos_autorizados(p_contrato uuid)
                RETURNS TABLE("DocumentoId" uuid, "TrabajadorId" uuid, "TrabajadorNombre" text, "TrabajadorApellidos" text,
                              "TrabajadorDni" text, "TipoDocumentoNombre" text, "FechaEmision" date, "FechaVencimiento" date,
                              "EstadoVigencia" integer, "SoloConclusionAptitud" boolean, "SubidoPorQuienLee" boolean{{columna}})
                LANGUAGE plpgsql SECURITY DEFINER
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
            #variable_conflict use_column
            DECLARE
                v_lector uuid;
                v_usuario uuid;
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
                v_usuario := public.app_ctx_usuario_id();
                v_hoy := (pg_catalog.now() AT TIME ZONE 'Europe/Madrid')::date;
                SELECT * INTO v_lec FROM public.app_inbound_lectura_del_contrato(v_lector, p_contrato, v_hoy);
                IF NOT FOUND THEN
                    RETURN;
                END IF;
                RETURN QUERY
                    WITH lec AS MATERIALIZED (
                        SELECT 1 AS ok
                          FROM public.app_inbound_lectura_del_contrato(v_lector, p_contrato, v_hoy) l
                         WHERE l.tenant_contratista = v_lec.tenant_contratista
                           AND l.consentimiento_id = v_lec.consentimiento_id
                           AND l.centro_id = v_lec.centro_id),
                    traza AS (
                        INSERT INTO public."AccesosLecturaInbound" ("Id", "TenantId", "AutorizacionId", "ConsentimientoId", "ContratoAccesoId",
                                                                    "TenantLectorId", "TenantOrigenLectorId", "UsuarioId", "DocumentoId", "Tipo", "MomentoUtc")
                        SELECT public.app_inbound_nuevo_id(), v_lec.tenant_contratista, NULL::uuid, v_lec.consentimiento_id, p_contrato,
                               v_lector, NULLIF(public.app_ctx_tenant_origen_id(), v_lector), v_usuario, NULL::uuid, 'Listado', pg_catalog.now()
                          FROM lec)
                    SELECT d."Id", d."TrabajadorId", t."Nombre"::text, t."Apellidos"::text, t."Dni"::text, td."Nombre"::text,
                           d."FechaEmision", d."FechaVencimiento", d."EstadoVigencia", td."SoloConclusionAptitud",
                           COALESCE(d."SubidoPorUsuarioId" = v_usuario OR d."SubidoPorActorRealUsuarioId" = v_usuario, false){{expresion}}
                      FROM public."Documentos" d
                      JOIN public."TiposDocumento" td ON td."TenantId" = d."TenantId" AND td."Id" = d."TipoDocumentoId"
                      LEFT JOIN public."Trabajadores" t ON t."TenantId" = d."TenantId" AND t."Id" = d."TrabajadorId"
                     WHERE d."TenantId" = v_lec.tenant_contratista
                       AND EXISTS (SELECT 1 FROM lec)
                       AND d."Id" IN (SELECT public.app_inbound_documentos_del_contrato(
                                          v_lec.tenant_contratista, v_lector, p_contrato, v_lec.centro_id))
                     ORDER BY d."TrabajadorId" NULLS FIRST, td."Nombre", d."FechaEmision", d."Id";
            END;
            $$;
                REVOKE ALL ON FUNCTION public.app_inbound_documentos_autorizados(uuid) FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;
                GRANT EXECUTE ON FUNCTION public.app_inbound_documentos_autorizados(uuid) TO cae_app_runtime;
                EXECUTE pg_catalog.format('ALTER FUNCTION public.app_inbound_documentos_autorizados(uuid) OWNER TO %I', v_propietario);
            END;
            $migracion$;
            """.ReplaceLineEndings("\n");
    }
}
