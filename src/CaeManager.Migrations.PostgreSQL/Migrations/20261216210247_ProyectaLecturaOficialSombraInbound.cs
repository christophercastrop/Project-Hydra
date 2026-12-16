using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <inheritdoc />
    public partial class ProyectaLecturaOficialSombraInbound : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Una sola apertura X-1 y su traza habitual. Sin permisos de aplicación hasta que el
            // consumidor compruebe capacidades, cartera y ausencia de impersonación.
            migrationBuilder.Sql("""
                DO $migracion$
                DECLARE
                    v_propietario name;
                BEGIN
                    SELECT pg_catalog.pg_get_userbyid(p.proowner) INTO STRICT v_propietario
                      FROM pg_catalog.pg_proc p
                     WHERE p.oid = 'public.app_inbound_archivo_autorizado(uuid,uuid)'::regprocedure;

                    CREATE FUNCTION public.app_inbound_apertura_sombra(p_contrato uuid, p_documento uuid)
                        RETURNS TABLE("DocumentoId" uuid, "TenantPropietarioId" uuid, "ArchivoUrl" text,
                                      "SoloConclusionAptitud" boolean, "Huella" text, "Perfil" text,
                                      "AnalizadaEnUtc" timestamptz, "Confianza" text, "Cotejo" text,
                                      "Emision" date, "Periodo" text)
                        LANGUAGE plpgsql SECURITY DEFINER
                        SET search_path TO 'pg_catalog', 'pg_temp'
                        AS $funcion$
                    DECLARE
                        v_apertura record;
                    BEGIN
                        IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles
                                        WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                            RAISE EXCEPTION 'Sin autoridad para leer el original de otro Tenant.' USING ERRCODE = '42501';
                        END IF;
                        SELECT * INTO v_apertura FROM public.app_inbound_archivo_autorizado(p_contrato, p_documento);
                        IF NOT FOUND THEN
                            RETURN;
                        END IF;
                        -- Releer tras la traza, sin reutilizar una instantánea anterior a la apertura.
                        RETURN QUERY
                            SELECT a."DocumentoId", a."TenantPropietarioId", a."ArchivoUrl", a."SoloConclusionAptitud",
                                   s.huella, s.perfil, s.analizada, s.confianza, s.cotejo, s.emision, s.periodo
                              FROM (SELECT v_apertura."DocumentoId" AS "DocumentoId", v_apertura."TenantPropietarioId" AS "TenantPropietarioId",
                                           v_apertura."ArchivoUrl" AS "ArchivoUrl", v_apertura."SoloConclusionAptitud" AS "SoloConclusionAptitud") a
                              LEFT JOIN LATERAL (
                                SELECT v."HuellaOriginalSha256"::text AS huella, v."Perfil"::text AS perfil,
                                       v."CreadaEnUtc" AS analizada, v."NivelConfianza"::text AS confianza,
                                       v."ResultadoCotejo"::text AS cotejo, v."FechaEmisionDetectada" AS emision,
                                       CASE WHEN v."Perfil" IN ('Rlc','Rnt')
                                             AND v."PeriodoDetectado" ~ '^[0-9]{4}-(0[1-9]|1[0-2])$'
                                            THEN v."PeriodoDetectado"::text END AS periodo
                                  FROM public."Documentos" d
                                  JOIN public."TiposDocumento" t ON t."TenantId" = d."TenantId" AND t."Id" = d."TipoDocumentoId"
                                  JOIN public."VerificacionesDocumentoOficial" v
                                    ON v."TenantId" = d."TenantId" AND v."DocumentoId" = d."Id"
                                 WHERE d."TenantId" = a."TenantPropietarioId" AND d."Id" = a."DocumentoId"
                                   AND d."TrabajadorId" IS NULL AND d."EmpresaId" IS NOT NULL
                                   AND d."ArchivoUrl" = a."ArchivoUrl" AND NOT a."SoloConclusionAptitud"
                                   AND d."SubidoPorUsuarioId" IS DISTINCT FROM public.app_ctx_usuario_id()
                                   AND d."SubidoPorActorRealUsuarioId" IS DISTINCT FROM public.app_ctx_usuario_id()
                                   AND t."AmbitoAplicacion" = 'Empresa' AND NOT t."Archivado" AND NOT t."SoloConclusionAptitud"
                                   AND t."Sensibilidad" IN ('SinDatosPersonales','DatosPersonales')
                                   AND t."PerfilDocumentoOficial" = v."Perfil" AND v."Perfil" IN ('CorrienteTgss','Rlc','Rnt','Ita')
                                   AND v."Decision" = 'RevisionRequerida' AND v."HuellaOriginalSha256" ~ '^[0-9a-f]{64}$'
                                   AND EXISTS (
                                       SELECT 1 FROM public.app_inbound_lectura_del_contrato(
                                           public.app_ctx_tenant_id(), p_contrato, (pg_catalog.now() AT TIME ZONE 'Europe/Madrid')::date) l
                                        WHERE l.tenant_contratista = d."TenantId"
                                          AND d."Id" IN (SELECT public.app_inbound_documentos_del_contrato(
                                              l.tenant_contratista, public.app_ctx_tenant_id(), p_contrato, l.centro_id)))
                              ) s ON true;
                    END;
                    $funcion$;
                    REVOKE ALL ON FUNCTION public.app_inbound_apertura_sombra(uuid,uuid)
                        FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
                    EXECUTE pg_catalog.format('ALTER FUNCTION public.app_inbound_apertura_sombra(uuid,uuid) OWNER TO %I', v_propietario);
                END;
                $migracion$;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP FUNCTION public.app_inbound_apertura_sombra(uuid,uuid);");
        }
    }
}
