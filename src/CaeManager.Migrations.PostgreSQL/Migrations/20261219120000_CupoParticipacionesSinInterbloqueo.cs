using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>
    /// Issue 734: la clave ajena de una Participación nueva ya tiene <c>FOR KEY SHARE</c> sobre su contrato de acceso cuando el
    /// disparador del cupo pide el suyo. Con <c>FOR UPDATE</c>, dos altas simultáneas se esperaban entre sí (40P01).
    /// <c>FOR NO KEY UPDATE</c> convive con la clave ajena y sigue excluyendo a otra alta con Participación padre y a todo
    /// UPDATE del contrato.
    /// <para>
    /// Reescritura por texto sobre <c>pg_get_functiondef</c>, como <see cref="RegistroIncidenteDistingueSinUsuario"/>: conserva
    /// el resto del cuerpo, la firma, el propietario, los permisos, <c>search_path</c> y los disparadores. Falla si el bloqueo
    /// que espera no aparece exactamente una vez.
    /// </para>
    /// </summary>
    public partial class CupoParticipacionesSinInterbloqueo : Migration
    {
        private const string BloqueoConClave = """c."Id" = contrato FOR UPDATE;""";
        private const string BloqueoSinClave = """c."Id" = contrato FOR NO KEY UPDATE;""";

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder) =>
            migrationBuilder.Sql(Reescritura(BloqueoConClave, BloqueoSinClave));

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder) =>
            migrationBuilder.Sql(Reescritura(BloqueoSinClave, BloqueoConClave));

        private static string Reescritura(string antes, string despues) => $$"""
            DO $migracion$
            DECLARE
                funcion regprocedure := 'public.app_guardar_cadena_participaciones()'::regprocedure;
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