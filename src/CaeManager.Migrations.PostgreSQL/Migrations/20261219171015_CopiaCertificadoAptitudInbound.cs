using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>
    /// El Tenant TCE autorizado lee siempre el certificado de aptitud y conserva su copia (Chris, 2026-12-19).
    /// <list type="bullet">
    /// <item>Marca «solo conclusión de aptitud» el tipo inicial «Certificado de aptitud médica»: el del Tenant inicial por su Id
    /// y la copia de cada Tenant por la huella que dejan la siembra y la migración del catálogo (nombre exacto, ámbito,
    /// salud, grupo y dato de renuncia). Un tipo creado a mano con ese nombre antes de
    /// <c>RevisaCatalogoTiposDocumentoGruposYArchivado</c> recibió la misma huella; lo distingue la auditoría de su alta, que en
    /// la siembra no tiene usuario y en la pantalla sí. Sin esa fila, o si el tipo se llamó alguna vez de otro modo, no se
    /// marca. Una copia archivada, tampoco. El índice único de Tenant y nombre impide que haya dos candidatos.</item>
    /// <item>El CHECK admite una evidencia de aptitud con archivo y huella, o sin ninguno de los dos: las anteriores siguen
    /// siendo válidas y la versión desplegada las sigue escribiendo sin copia durante el relevo.</item>
    /// <item><c>app_inbound_bloquear_certificado_aptitud</c> bloquea el original igual que
    /// <c>app_inbound_bloquear_fechas_documento</c>, a la que llama, y coteja el archivo de un tipo marcado. La otra no cambia:
    /// el veredicto previo, el lote y el modo sombra siguen sin poder copiar un certificado.</item>
    /// <item><c>app_inbound_documentos_del_contrato</c> excluye las renuncias (<c>EsRenuncia</c>), que con el tipo marcado
    /// pasarían a leerse: solo se lee el certificado. Y solo acepta la marca con el nombre exacto del certificado, como
    /// <c>TipoDocumento</c>: un tipo renombrado deja de leerse aunque la marca siguiera en la fila.</item>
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
            UPDATE public."TiposDocumento" t
            SET "SoloConclusionAptitud" = true
            WHERE t."TenantId" <> '00000000-0000-0000-0000-000000000001'
              AND t."Nombre" = 'Certificado de aptitud médica'
              AND t."AmbitoAplicacion" = 'Trabajador'
              AND t."Sensibilidad" = 'CategoriaEspecialSalud'
              AND t."Grupo" = 'VigilanciaDeLaSalud'
              AND t."DatosAdicionales" = 8
              AND NOT t."Archivado"
              AND NOT t."SoloConclusionAptitud"
              AND EXISTS (SELECT 1 FROM public."RegistrosAuditoria" r
                           WHERE r."TenantId" = t."TenantId" AND r."EntidadTipo" = 'TipoDocumento' AND r."EntidadId" = t."Id" AND r."Accion" = 'Creado'
                             AND (strpos(r."DatosDespues", '"Nombre":"Certificado de aptitud médica"') > 0
                                  OR strpos(r."DatosDespues", '"Nombre":"Certificado de aptitud m\u00E9dica"') > 0))
              AND NOT EXISTS (SELECT 1 FROM public."RegistrosAuditoria" r
                               WHERE r."TenantId" = t."TenantId" AND r."EntidadTipo" = 'TipoDocumento' AND r."EntidadId" = t."Id"
                                 AND ((r."Accion" = 'Creado' AND (r."UsuarioId" IS NOT NULL OR r."ActorRealUsuarioId" IS NOT NULL OR r."TipoActor" = 'IntegracionExterna'))
                                      OR (r."Accion" = 'Modificado' AND strpos(r."DatosDespues", '"Nombre":') > 0)));
            """;

        // Deshacerla quita todas las marcas: si alguna quedara, la función restaurada dejaría leer las renuncias. Antes solo
        // marcaba un tipo la siembra de la demo; en ese entorno hay que volver a sembrar para recuperarla.
        internal const string DesmarcarCopiasDelCertificado = """
            UPDATE public."TiposDocumento"
            SET "SoloConclusionAptitud" = false
            WHERE "TenantId" <> '00000000-0000-0000-0000-000000000001'
              AND "SoloConclusionAptitud";
            """;

        // UpdateData marca por Id. Si el Tenant inicial renombró el tipo alguna vez, aunque recuperara el nombre, o lo archivó, ya
        // no consta que todo lo que guarda sea el certificado: mismas condiciones que en las copias.
        internal const string DesmarcarInicialRenombrado = """
            UPDATE public."TiposDocumento" t SET "SoloConclusionAptitud" = false
            WHERE t."Id" = '10000000-0000-0000-0000-000000000001'
              AND (t."Nombre" <> 'Certificado de aptitud médica' OR t."Archivado"
                   OR EXISTS (SELECT 1 FROM public."RegistrosAuditoria" r
                               WHERE r."TenantId" = t."TenantId" AND r."EntidadTipo" = 'TipoDocumento' AND r."EntidadId" = t."Id"
                                 AND r."Accion" = 'Modificado' AND strpos(r."DatosDespues", '"Nombre":') > 0));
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
                IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles
                                WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                    RAISE EXCEPTION 'El rol % no evita la RLS: no se puede cotejar el certificado del Tenant propietario', current_user;
                END IF;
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
            migrationBuilder.Sql(PropietarioFuncionesInbound.Comprobar);
            migrationBuilder.Sql(MarcarCopiasDelCertificado);
            migrationBuilder.Sql(BloquearCertificado);
            migrationBuilder.Sql(MensajeDelDisparador("no lleva archivo: solo la conclusión.", "lleva la conclusión transcrita."));
            migrationBuilder.Sql(Reescritura(DocumentosDelContrato, SinAnonimizar, SinAnonimizarNiRenuncia));
            migrationBuilder.Sql(Reescritura(DocumentosDelContrato, ConMarca, ConMarcaYNombre));

            migrationBuilder.DropCheckConstraint(
                name: "CK_EvidenciasInbound_ArchivoSegunConclusion",
                table: "EvidenciasInbound");

            migrationBuilder.UpdateData(
                table: "TiposDocumento",
                keyColumn: "Id",
                keyValue: new Guid("10000000-0000-0000-0000-000000000001"),
                column: "SoloConclusionAptitud",
                value: true);
            migrationBuilder.Sql(DesmarcarInicialRenombrado);

            migrationBuilder.AddCheckConstraint(
                name: "CK_EvidenciasInbound_ArchivoSegunConclusion",
                table: "EvidenciasInbound",
                sql: "(\"SoloConclusionAptitud\" AND (\"ArchivoUrl\" IS NULL) = (\"HuellaSha256\" IS NULL) AND \"ConclusionAptitud\" IS NOT NULL) OR (NOT \"SoloConclusionAptitud\" AND \"ArchivoUrl\" IS NOT NULL AND \"HuellaSha256\" IS NOT NULL AND \"ConclusionAptitud\" IS NULL)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(PropietarioFuncionesInbound.Comprobar);
            migrationBuilder.Sql(ExigirQueNoHayaCopias);
            migrationBuilder.Sql(DesmarcarCopiasDelCertificado);
            migrationBuilder.Sql(Reescritura(DocumentosDelContrato, ConMarcaYNombre, ConMarca));
            migrationBuilder.Sql(Reescritura(DocumentosDelContrato, SinAnonimizarNiRenuncia, SinAnonimizar));
            migrationBuilder.Sql(MensajeDelDisparador("lleva la conclusión transcrita.", "no lleva archivo: solo la conclusión."));
            migrationBuilder.Sql("DROP FUNCTION public.app_inbound_bloquear_certificado_aptitud(uuid, uuid, text);");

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

        private const string DocumentosDelContrato = "app_inbound_documentos_del_contrato(uuid, uuid, uuid, uuid)";
        private const string SinAnonimizar = "AND d.\"AnonimizadoEnUtc\" IS NULL";
        private const string SinAnonimizarNiRenuncia = SinAnonimizar + " AND NOT d.\"EsRenuncia\"";

        private const string ConMarca = "OR td.\"SoloConclusionAptitud\")";
        private const string ConMarcaYNombre = "OR (td.\"SoloConclusionAptitud\" AND td.\"Nombre\" = 'Certificado de aptitud médica'))";

        // La regla del disparador no cambia, solo su mensaje.
        private static string MensajeDelDisparador(string antes, string despues) =>
            Reescritura("app_evidencias_inbound_tipo_solo_conclusion()", antes, despues);

        // Reescritura por texto, como CupoParticipacionesSinInterbloqueo.
        private static string Reescritura(string funcion, string antes, string despues) => $$"""
            DO $migracion$
            DECLARE
                funcion regprocedure := 'public.{{funcion}}'::regprocedure;
                definicion text := pg_catalog.pg_get_functiondef(funcion);
                antes text := '{{antes.Replace("'", "''")}}';
            BEGIN
                IF (length(definicion) - length(replace(definicion, antes, ''))) / length(antes) <> 1 THEN
                    RAISE EXCEPTION 'No se puede reescribir de forma inequívoca la función %: se esperaba una sola vez «%».', funcion, antes;
                END IF;
                EXECUTE replace(definicion, antes, '{{despues.Replace("'", "''")}}');
            END
            $migracion$;
            """.ReplaceLineEndings("\n");
    }
}
