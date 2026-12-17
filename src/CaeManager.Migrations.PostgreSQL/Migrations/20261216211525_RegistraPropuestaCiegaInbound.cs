using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <inheritdoc />
    public partial class RegistraPropuestaCiegaInbound : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(PropietarioFuncionesInbound.Comprobar);
            migrationBuilder.Sql("""
                CREATE FUNCTION public.app_inbound_registrar_sombra(
                    p_contrato uuid, p_documento uuid, p_archivo text, p_origen uuid, p_tipo uuid, p_huella text,
                    p_emision date, p_vencimiento date, p_reglas text, p_motivo text)
                    RETURNS void LANGUAGE plpgsql SECURITY DEFINER
                    SET search_path TO 'pg_catalog', 'pg_temp'
                    AS $funcion$
                DECLARE
                    v_lector uuid;
                    v_usuario uuid;
                    v_original record;
                BEGIN
                    IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles
                                    WHERE rolname = current_user AND (rolsuper OR rolbypassrls))
                       OR NOT COALESCE(public.app_ctx_valido(), false)
                       OR public.app_ctx_tenant_id() IS NULL OR public.app_ctx_usuario_id() IS NULL THEN
                        RAISE EXCEPTION 'Sin contexto de registro de Inbound.' USING ERRCODE = '42501';
                    END IF;
                    v_lector := public.app_ctx_tenant_id();
                    v_usuario := public.app_ctx_usuario_id();
                    SELECT * INTO v_original FROM public.app_inbound_bloquear_fechas_documento(p_contrato, p_documento, p_archivo);
                    IF NOT FOUND OR NOT v_original."ArchivoCoincide"
                        OR v_original."FechaEmision" IS DISTINCT FROM p_emision
                        OR v_original."FechaVencimiento" IS DISTINCT FROM p_vencimiento THEN
                        RETURN;
                    END IF;

                    -- Solo se inserta en el Tenant TCE firmado. Nunca se devuelve si había muestra o qué propuso.
                    INSERT INTO public."ObservacionesSombraInbound"
                        ("Id", "TenantId", "ContratoAccesoId", "TenantOrigenId", "DocumentoOrigenId", "TipoDocumentoId",
                         "HuellaOriginalSha256", "FechaEmision", "FechaVencimiento", "VersionReglas", "Propuesta", "Motivo", "OcultaAlGestorCae")
                    SELECT public.app_inbound_nuevo_id(), v_lector, p_contrato, p_origen, p_documento, p_tipo,
                           p_huella, p_emision, p_vencimiento, p_reglas,
                           CASE WHEN p_motivo = 'Coincidencia' THEN 'Validar' ELSE 'Abstenerse' END, p_motivo, true
                      FROM public."Documentos" d
                      JOIN public."TiposDocumento" origen ON origen."TenantId" = d."TenantId" AND origen."Id" = d."TipoDocumentoId"
                      JOIN public."TiposDocumento" destino ON destino."TenantId" = v_lector AND destino."Id" = p_tipo
                     WHERE d."TenantId" = p_origen AND d."Id" = p_documento AND d."EmpresaId" IS NOT NULL
                       AND d."TrabajadorId" IS NULL AND d."ArchivoUrl" = p_archivo
                       AND d."SubidoPorUsuarioId" IS DISTINCT FROM v_usuario
                       AND d."SubidoPorActorRealUsuarioId" IS DISTINCT FROM v_usuario
                       AND origen."AmbitoAplicacion" = 'Empresa' AND destino."AmbitoAplicacion" = 'Empresa'
                       AND NOT origen."Archivado" AND NOT destino."Archivado"
                       AND origen."Sensibilidad" IN ('SinDatosPersonales','DatosPersonales')
                       AND destino."Sensibilidad" IN ('SinDatosPersonales','DatosPersonales')
                       AND destino."PerfilDocumentoOficial" IN ('CorrienteTgss','Rlc','Rnt','Ita')
                       AND p_reglas COLLATE "C" ~ '^(experimental-sello-2|emisor-confirmado-2)/(CorrienteTgss|Rlc|Rnt|Ita)/(na|sin-mes|[0-9]{4}-(0[1-9]|1[0-2]))/[0-9A-F]{64}$'
                       AND pg_catalog.split_part(p_reglas, '/', 2) = destino."PerfilDocumentoOficial"
                       AND p_motivo <> 'PropuestaModelo'
                       AND EXISTS (SELECT 1 FROM public."AccesosLecturaInbound" a
                                    WHERE a."TenantId" = p_origen AND a."TenantLectorId" = v_lector
                                      AND a."UsuarioId" = v_usuario AND a."Tipo" = 'Apertura'
                                      AND a."ContratoAccesoId" = p_contrato AND a."DocumentoId" = p_documento
                                      AND a."MomentoUtc" BETWEEN pg_catalog.clock_timestamp() - interval '5 minutes'
                                                            AND pg_catalog.clock_timestamp())
                       AND NOT EXISTS (SELECT 1 FROM public."VeredictosInbound" v WHERE v."TenantId" = v_lector
                                        AND v."ContratoAccesoId" = p_contrato AND v."DocumentoOrigenId" = p_documento)
                       AND NOT EXISTS (SELECT 1 FROM public."EvidenciasInbound" e WHERE e."TenantId" = v_lector
                                        AND e."ContratoAccesoId" = p_contrato AND e."DocumentoOrigenId" = p_documento)
                       AND (p_motivo <> 'Coincidencia' OR EXISTS (
                            SELECT 1 FROM public."VerificacionesDocumentoOficial" v
                             WHERE v."TenantId" = p_origen AND v."DocumentoId" = p_documento
                               AND v."HuellaOriginalSha256" = p_huella AND v."FechaEmisionDetectada" = p_emision
                               AND v."Perfil" = origen."PerfilDocumentoOficial" AND v."Perfil" = destino."PerfilDocumentoOficial"
                               AND v."ResultadoCotejo" = 'Coincide' AND v."Decision" = 'RevisionRequerida'
                               AND v."CreadaEnUtc" BETWEEN d."CreadoEnUtc" AND pg_catalog.clock_timestamp()
                               AND ((v."NivelConfianza" = 'FirmaValida' AND p_reglas LIKE 'experimental-sello-2/%')
                                 OR (v."NivelConfianza" = 'VerificadoOficialmente' AND p_reglas LIKE 'emisor-confirmado-2/%'))
                               AND (v."Perfil" NOT IN ('Rnt','Rlc')
                                 OR (v."PeriodoDetectado" = pg_catalog.split_part(p_reglas, '/', 3)
                                     AND v."PeriodoDetectado" = pg_catalog.to_char(p_emision::timestamp, 'YYYY-MM')
                                     AND EXTRACT(DAY FROM p_emision) = 1))))
                    ON CONFLICT DO NOTHING;
                END;
                $funcion$;
                REVOKE ALL ON FUNCTION public.app_inbound_registrar_sombra(uuid,uuid,text,uuid,uuid,text,date,date,text,text)
                    FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;
                GRANT EXECUTE ON FUNCTION public.app_inbound_registrar_sombra(uuid,uuid,text,uuid,uuid,text,date,date,text,text) TO cae_app_runtime;
                GRANT EXECUTE ON FUNCTION public.app_inbound_apertura_sombra(uuid,uuid) TO cae_app_runtime;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                REVOKE EXECUTE ON FUNCTION public.app_inbound_apertura_sombra(uuid,uuid) FROM cae_app_runtime;
                DROP FUNCTION public.app_inbound_registrar_sombra(uuid,uuid,text,uuid,uuid,text,date,date,text,text);
                """);
        }
    }
}
