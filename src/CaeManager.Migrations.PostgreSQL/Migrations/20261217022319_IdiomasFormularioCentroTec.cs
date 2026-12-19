using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <inheritdoc />
    public partial class IdiomasFormularioCentroTec : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(PropietarioFuncionesInbound.Comprobar);
            migrationBuilder.Sql("""
                CREATE FUNCTION public.app_inbound_tec_idiomas_formulario(p_contrato uuid)
                RETURNS TABLE("ContratoAccesoId" uuid, "RequisitoId" uuid, "TipoDocumentoId" uuid, "Entidad" text,
                              "PublicacionId" uuid, "Idioma" text, "Colectivo" boolean)
                LANGUAGE plpgsql VOLATILE SECURITY DEFINER
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $lectura$
                BEGIN
                    IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles
                                    WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                        RAISE EXCEPTION 'El rol % no evita la RLS para comprobar los datos del Tenant propietario.', current_user;
                    END IF;
                    IF NOT COALESCE(public.app_ctx_valido(), false) OR public.app_ctx_tenant_id() IS NULL
                       OR public.app_ctx_usuario_id() IS NULL THEN
                        RAISE EXCEPTION 'Se requiere contexto firmado del Tenant TEC y usuario.' USING ERRCODE = '42501';
                    END IF;
                    -- X-2 determina la participación, la línea, las fechas y los ajustes del contrato.
                    -- El plan del Tenant TEC aplica después la máscara y las excepciones de cada sujeto.
                    RETURN QUERY
                        SELECT DISTINCT x."ContratoAccesoId", x."RequisitoId", x."TipoDocumentoId", x."Entidad",
                               f."Id", f."Idioma"::text, cardinality(f."Columnas") > 0
                          FROM public.app_inbound_tec_requerimientos() x
                          JOIN public."ContratosAcceso" c ON c."Id" = x."ContratoAccesoId" AND c."CentroId" = x."CentroId"
                          JOIN public."PublicacionesFormularioCentro" f ON f."TenantId" = c."TenantId"
                               AND f."CentroId" = x."CentroId" AND f."RequisitoId" = x."RequisitoId"
                          JOIN public."Centros" z ON z."TenantId" = f."TenantId" AND z."Id" = f."CentroId"
                          JOIN public."TiposDocumento" t ON t."TenantId" = f."TenantId" AND t."Id" = x."TipoDocumentoId"
                          JOIN public."PlantillasDocumentoVersion" v ON v."TenantId" = f."TenantId"
                               AND v."Id" = f."PlantillaDocumentoVersionId"
                          JOIN public."PlantillasDocumento" p ON p."TenantId" = v."TenantId" AND p."Id" = v."PlantillaDocumentoId"
                               AND p."VersionActualId" = v."Id" AND p."TipoDocumentoId" = t."Id" AND p."CentroId" = z."Id"
                         WHERE x."ContratoAccesoId" = p_contrato AND x."CapaPlantilla" = 'DeCentro'
                           AND x."AmbitoDocumento" = 'EspecificoCentro' AND f."RetiradaEnUtc" IS NULL
                           AND NOT z."EstaEliminado" AND (p."ClienteId" IS NULL OR p."ClienteId" = z."ClienteId")
                           AND NOT t."Archivado" AND t."Sensibilidad" <> 'CategoriaEspecialSalud'
                           AND p."AmbitoAplicacion" = t."AmbitoAplicacion" AND p."AmbitoAplicacion" = x."Entidad"
                           AND p."Estado" = 'Activa' AND p."Origen" = 'Externa' AND p."FormatoOrigen" IN ('PdfVisual', 'PdfConCampos')
                           AND v."EstadoConfiguracion" = 'Confirmada' AND v."ConfirmadaEnUtc" <= f."PublicadaEnUtc"
                           AND starts_with(v."ArchivoOriginalUrl", replace(v."TenantId"::text, '-', '') || '/')
                           AND length(v."ArchivoOriginalUrl") > 33 AND strpos(substr(v."ArchivoOriginalUrl", 34), '/') = 0
                           AND strpos(v."ArchivoOriginalUrl", '..') = 0 AND strpos(v."ArchivoOriginalUrl", chr(92)) = 0
                           AND lower(v."HashSha256ArchivoOriginal") = f."HuellaSha256";
                END
                $lectura$;
                REVOKE ALL ON FUNCTION public.app_inbound_tec_idiomas_formulario(uuid)
                    FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;
                GRANT EXECUTE ON FUNCTION public.app_inbound_tec_idiomas_formulario(uuid) TO cae_app_runtime;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP FUNCTION public.app_inbound_tec_idiomas_formulario(uuid);");
        }
    }
}
