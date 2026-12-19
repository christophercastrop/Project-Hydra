using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>
    /// El Tenant TCE autorizado lee siempre el certificado de aptitud y conserva su copia (Chris, 2026-12-19).
    /// <list type="bullet">
    /// <item>Marca «solo conclusión de aptitud» el tipo inicial «Certificado de aptitud médica»: el del Tenant inicial por su Id
    /// y la copia de cada Tenant por la huella que solo dejan la siembra y la migración del catálogo (nombre exacto, ámbito,
    /// salud, grupo y dato de renuncia; ningún Command escribe los dos últimos). Una copia renombrada o archivada no se toca.</item>
    /// <item>El CHECK admite una evidencia de aptitud con archivo y huella, o sin ninguno de los dos: las anteriores siguen
    /// siendo válidas y la versión desplegada las sigue escribiendo sin copia durante el relevo.</item>
    /// <item><c>app_inbound_bloquear_certificado_aptitud</c> bloquea el original igual que
    /// <c>app_inbound_bloquear_fechas_documento</c>, a la que llama, y coteja el archivo de un tipo marcado. La otra no cambia:
    /// el veredicto previo, el lote y el modo sombra siguen sin poder copiar un certificado.</item>
    /// </list>
    /// </summary>
    public partial class CopiaCertificadoAptitudInbound : Migration
    {
        internal const string MarcarCopiasDelCertificado = """
            DO $$
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                    RAISE EXCEPTION 'CopiaCertificadoAptitudInbound necesita un migrador superusuario o con BYPASSRLS para marcar el certificado de aptitud de cada Tenant';
                END IF;
            END
            $$;
            UPDATE public."TiposDocumento"
            SET "SoloConclusionAptitud" = true
            WHERE "TenantId" <> '00000000-0000-0000-0000-000000000001'
              AND "Nombre" = 'Certificado de aptitud médica'
              AND "AmbitoAplicacion" = 'Trabajador'
              AND "Sensibilidad" = 'CategoriaEspecialSalud'
              AND "Grupo" = 'VigilanciaDeLaSalud'
              AND "DatosAdicionales" = 8
              AND NOT "Archivado"
              AND NOT "SoloConclusionAptitud";
            """;

        private const string BloquearCertificado = """
            CREATE FUNCTION public.app_inbound_bloquear_certificado_aptitud(p_contrato uuid, p_documento uuid, p_archivo text)
                RETURNS TABLE("FechaEmision" date, "FechaVencimiento" date, "ArchivoCoincide" boolean)
                LANGUAGE plpgsql SECURITY DEFINER
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
            #variable_conflict use_column
            DECLARE
                v_fila record;
            BEGIN
                IF NOT COALESCE(public.app_ctx_valido(), false) OR public.app_ctx_tenant_id() IS NULL OR public.app_ctx_usuario_id() IS NULL THEN
                    RAISE EXCEPTION 'Sin contexto firmado con Tenant y usuario: no se lee nada de otro Tenant.' USING ERRCODE = '42501';
                END IF;
                -- Autoriza, bloquea la fila y vuelve a autorizar. Sin fila, el Documento no es legible.
                SELECT * INTO v_fila FROM public.app_inbound_bloquear_fechas_documento(p_contrato, p_documento, p_archivo);
                IF NOT FOUND THEN
                    RETURN;
                END IF;
                -- Otra sentencia, para ver el archivo confirmado durante la espera del bloqueo.
                RETURN QUERY SELECT v_fila."FechaEmision", v_fila."FechaVencimiento", EXISTS (
                    SELECT 1 FROM public."Documentos" d
                      JOIN public."TiposDocumento" td ON td."TenantId" = d."TenantId" AND td."Id" = d."TipoDocumentoId"
                     WHERE d."Id" = p_documento AND d."ArchivoUrl" = p_archivo AND td."SoloConclusionAptitud");
            END;
            $$;

            REVOKE ALL ON FUNCTION public.app_inbound_bloquear_certificado_aptitud(uuid, uuid, text) FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;
            GRANT EXECUTE ON FUNCTION public.app_inbound_bloquear_certificado_aptitud(uuid, uuid, text) TO cae_app_runtime;
            """;

        // Volver atrás borraría la prueba de que el Trabajador estaba apto: se detiene antes de tocar nada.
        private const string ExigirQueNoHayaCopias = """
            DO $$
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                    RAISE EXCEPTION 'Deshacer CopiaCertificadoAptitudInbound necesita un migrador superusuario o con BYPASSRLS para ver las evidencias de todos los Tenants';
                END IF;
                IF EXISTS (SELECT 1 FROM public."EvidenciasInbound" WHERE "SoloConclusionAptitud" AND "ArchivoUrl" IS NOT NULL) THEN
                    RAISE EXCEPTION 'No se puede deshacer CopiaCertificadoAptitudInbound: hay evidencias de aptitud con copia del certificado.';
                END IF;
            END
            $$;
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(MarcarCopiasDelCertificado);
            migrationBuilder.Sql(BloquearCertificado);
            migrationBuilder.Sql(MensajeDelDisparador("no lleva archivo: solo la conclusión.", "lleva la conclusión transcrita."));

            migrationBuilder.DropCheckConstraint(
                name: "CK_EvidenciasInbound_ArchivoSegunConclusion",
                table: "EvidenciasInbound");

            migrationBuilder.UpdateData(
                table: "TiposDocumento",
                keyColumn: "Id",
                keyValue: new Guid("10000000-0000-0000-0000-000000000001"),
                column: "SoloConclusionAptitud",
                value: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_EvidenciasInbound_ArchivoSegunConclusion",
                table: "EvidenciasInbound",
                sql: "(\"SoloConclusionAptitud\" AND (\"ArchivoUrl\" IS NULL) = (\"HuellaSha256\" IS NULL) AND \"ConclusionAptitud\" IS NOT NULL) OR (NOT \"SoloConclusionAptitud\" AND \"ArchivoUrl\" IS NOT NULL AND \"HuellaSha256\" IS NOT NULL AND \"ConclusionAptitud\" IS NULL)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(ExigirQueNoHayaCopias);
            migrationBuilder.Sql(MensajeDelDisparador("lleva la conclusión transcrita.", "no lleva archivo: solo la conclusión."));
            migrationBuilder.Sql("DROP FUNCTION public.app_inbound_bloquear_certificado_aptitud(uuid, uuid, text);");
            // Las marcas de los demás Tenants se conservan: la versión anterior las admite y no se sabe cuáles ya estaban.

            migrationBuilder.DropCheckConstraint(
                name: "CK_EvidenciasInbound_ArchivoSegunConclusion",
                table: "EvidenciasInbound");

            migrationBuilder.UpdateData(
                table: "TiposDocumento",
                keyColumn: "Id",
                keyValue: new Guid("10000000-0000-0000-0000-000000000001"),
                column: "SoloConclusionAptitud",
                value: false);

            migrationBuilder.AddCheckConstraint(
                name: "CK_EvidenciasInbound_ArchivoSegunConclusion",
                table: "EvidenciasInbound",
                sql: "(\"SoloConclusionAptitud\" AND \"ArchivoUrl\" IS NULL AND \"HuellaSha256\" IS NULL AND \"ConclusionAptitud\" IS NOT NULL) OR (NOT \"SoloConclusionAptitud\" AND \"ArchivoUrl\" IS NOT NULL AND \"HuellaSha256\" IS NOT NULL AND \"ConclusionAptitud\" IS NULL)");
        }

        // La regla del disparador no cambia, solo su mensaje. Reescritura por texto, como CupoParticipacionesSinInterbloqueo.
        private static string MensajeDelDisparador(string antes, string despues) => $$"""
            DO $migracion$
            DECLARE
                funcion regprocedure := 'public.app_evidencias_inbound_tipo_solo_conclusion()'::regprocedure;
                definicion text := pg_catalog.pg_get_functiondef(funcion);
                antes text := '{{antes}}';
            BEGIN
                IF (length(definicion) - length(replace(definicion, antes, ''))) / length(antes) <> 1 THEN
                    RAISE EXCEPTION 'No se puede reescribir de forma inequívoca la función %: se esperaba una sola vez «%».', funcion, antes;
                END IF;
                EXECUTE replace(definicion, antes, '{{despues}}');
            END
            $migracion$;
            """.ReplaceLineEndings("\n");
    }
}
