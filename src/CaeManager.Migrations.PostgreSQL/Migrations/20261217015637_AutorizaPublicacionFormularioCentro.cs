using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <inheritdoc />
    public partial class AutorizaPublicacionFormularioCentro : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                CREATE POLICY publicar_con_actor ON public."PublicacionesFormularioCentro"
                    AS RESTRICTIVE FOR INSERT TO cae_app_runtime
                    WITH CHECK ((SELECT public.app_ctx_valido())
                        AND "PublicadaPorUsuarioId" = (SELECT public.app_ctx_usuario_id())
                        AND "RetiradaEnUtc" IS NULL AND "RetiradaPorUsuarioId" IS NULL);
                CREATE POLICY retirar_con_actor ON public."PublicacionesFormularioCentro"
                    AS RESTRICTIVE FOR UPDATE TO cae_app_runtime
                    USING ((SELECT public.app_ctx_valido()) AND "RetiradaEnUtc" IS NULL)
                    WITH CHECK ((SELECT public.app_ctx_valido()) AND "RetiradaEnUtc" IS NOT NULL
                        AND "RetiradaPorUsuarioId" = (SELECT public.app_ctx_usuario_id()));
                GRANT INSERT ("Id", "TenantId", "CentroId", "RequisitoId", "PlantillaDocumentoVersionId",
                    "Idioma", "HuellaSha256", "CamposAbiertos", "Columnas", "FilasPorPagina", "Paso",
                    "PublicadaPorUsuarioId", "PublicadaEnUtc", "RetiradaPorUsuarioId", "RetiradaEnUtc"),
                    UPDATE ("RetiradaPorUsuarioId", "RetiradaEnUtc")
                    ON public."PublicacionesFormularioCentro" TO cae_app_runtime;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                REVOKE INSERT ("Id", "TenantId", "CentroId", "RequisitoId", "PlantillaDocumentoVersionId",
                    "Idioma", "HuellaSha256", "CamposAbiertos", "Columnas", "FilasPorPagina", "Paso",
                    "PublicadaPorUsuarioId", "PublicadaEnUtc", "RetiradaPorUsuarioId", "RetiradaEnUtc"),
                    UPDATE ("RetiradaPorUsuarioId", "RetiradaEnUtc")
                    ON public."PublicacionesFormularioCentro" FROM cae_app_runtime;
                DROP POLICY retirar_con_actor ON public."PublicacionesFormularioCentro";
                DROP POLICY publicar_con_actor ON public."PublicacionesFormularioCentro";
                """);
        }
    }
}
