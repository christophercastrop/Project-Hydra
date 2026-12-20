using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <inheritdoc />
    public partial class ArchivoFormularioCentroTec : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(PropietarioFuncionesInbound.Comprobar);
            migrationBuilder.Sql("""
                CREATE FUNCTION public.app_inbound_tec_formulario(p_contrato uuid, p_publicacion uuid, p_idioma text)
                RETURNS TABLE("TenantPropietarioId" uuid, "ContratoAccesoId" uuid, "RequisitoId" uuid,
                    "TipoDocumentoId" uuid, "Entidad" text, "PublicacionId" uuid, "Idioma" text,
                    "VersionId" uuid, "NumeroVersion" integer, "ArchivoUrl" text, "HuellaSha256" text,
                    "Formato" text, "FilasPorPagina" integer, "Paso" double precision,
                    "FechaInicio" date, "FechaFin" date, "Direccion" text, "Elementos" text)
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
                    -- La lista X-7 ya comprueba X-2, vigencia de la edición, clasificación y carpeta.
                    RETURN QUERY
                        SELECT v."TenantId", x."ContratoAccesoId", x."RequisitoId", x."TipoDocumentoId",
                               x."Entidad", f."Id", x."Idioma", v."Id", v."NumeroVersion", v."ArchivoOriginalUrl"::text,
                               f."HuellaSha256"::text, p."FormatoOrigen"::text, f."FilasPorPagina", f."Paso",
                               c."FechaInicio", c."FechaFin", z."Direccion"::text, datos.cajas::text
                          FROM public.app_inbound_tec_idiomas_formulario(p_contrato) x
                          JOIN public."ContratosAcceso" c ON c."Id" = x."ContratoAccesoId"
                          JOIN public."PublicacionesFormularioCentro" f ON f."Id" = x."PublicacionId"
                               AND f."TenantId" = c."TenantId" AND f."RequisitoId" = x."RequisitoId"
                               AND f."CentroId" = c."CentroId" AND f."RetiradaEnUtc" IS NULL
                          JOIN public."Centros" z ON z."TenantId" = f."TenantId" AND z."Id" = f."CentroId"
                          JOIN public."PlantillasDocumentoVersion" v ON v."TenantId" = f."TenantId"
                               AND v."Id" = f."PlantillaDocumentoVersionId"
                          JOIN public."PlantillasDocumento" p ON p."TenantId" = v."TenantId"
                               AND p."Id" = v."PlantillaDocumentoId" AND p."VersionActualId" = v."Id"
                          CROSS JOIN LATERAL (
                              SELECT jsonb_agg(jsonb_build_object(
                                  'Id', e."Id", 'Tipo', e."Tipo", 'Fuente', e."FuenteDato", 'Pagina', e."Pagina",
                                  'X', e."X", 'Y', e."Y", 'Ancho', e."Ancho", 'Alto', e."Alto",
                                  'Abierto', e."Id" = ANY(f."CamposAbiertos"), 'Columna', e."Id" = ANY(f."Columnas"),
                                  'Obligatorio', e."Obligatorio", 'NombreAcroForm', e."NombreCampoAcroForm",
                                  'Constante', CASE WHEN e."FuenteDato" = 'Constante' THEN e."ValorConstante" END
                              ) ORDER BY e."Id") AS cajas
                                FROM public."PlantillasElemento" e
                               WHERE e."TenantId" = v."TenantId" AND e."PlantillaDocumentoVersionId" = v."Id"
                              HAVING count(*) > 0
                                 AND count(*) FILTER (WHERE e."Id" = ANY(f."CamposAbiertos")) = cardinality(f."CamposAbiertos")
                                 AND count(*) FILTER (WHERE e."Id" = ANY(f."Columnas")) = cardinality(f."Columnas")
                          ) datos
                         WHERE x."ContratoAccesoId" = p_contrato AND x."PublicacionId" = p_publicacion
                           AND x."Idioma" = p_idioma AND v."TenantId" <> public.app_ctx_tenant_id();
                END
                $lectura$;
                REVOKE ALL ON FUNCTION public.app_inbound_tec_formulario(uuid,uuid,text)
                    FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;
                GRANT EXECUTE ON FUNCTION public.app_inbound_tec_formulario(uuid,uuid,text) TO cae_app_runtime;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP FUNCTION public.app_inbound_tec_formulario(uuid,uuid,text);");
        }
    }
}
