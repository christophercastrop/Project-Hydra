using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using static CaeManager.Migrations.PostgreSQL.Migrations.LecturaInboundPorParticipacion;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations;

/// <summary>
/// La concesión desvincula a la cuenta de su Coordinador CAE. Como EditarUsuarioCommand,
/// toma los candados de Administradores del Tenant y de cartera antes de la fila. El trigger
/// de alta vuelve a pedir el primero en la misma transacción. La decisión del Tenant TCE
/// solo comparte el de cartera y nunca pide el de Administradores del Tenant. En la misma
/// cuenta aún cabe 40P01 con el restablecimiento del segundo factor y la asignación de rol,
/// que pueden tomar la fila antes del candado de Administradores del Tenant. Al reactivar una
/// cuenta desactivada, el umbral de 365 días excluye la versión confirmada del FOR UPDATE.
/// </summary>
public partial class SerializaConcesionAdministradorConCartera : Migration
{
    private static string Anterior
    {
        get
        {
            // Solo la función, sin las políticas ni los GRANT. OR REPLACE conserva propietario y permisos.
            const string inicio = "CREATE FUNCTION public.app_conceder_administrador_por_plataforma(";
            const string fin = "$$;";
            var sql = new PlataformaConcedeAdministrador().UpOperations.OfType<SqlOperation>().Single().Sql;
            var desde = sql.IndexOf(inicio, StringComparison.Ordinal);
            var hasta = sql.IndexOf(fin, desde, StringComparison.Ordinal) + fin.Length;
            return UnaSolaVez(sql[desde..hasta], "CREATE FUNCTION", "CREATE OR REPLACE FUNCTION");
        }
    }

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        const string candadoAnterior = """
              -- Fila y luego candado, como app_serializar_alta_de_administrador, y los roles
              -- se leen ya bajo él.
              PERFORM public.app_bloquear_administradores_de_tenant(v_tenant);


            """;
        const string cuenta = "  -- La cuenta: del Tenant del contexto";
        const string candados = """
              -- No bloquear la cartera de una cuenta ajena al Tenant del contexto.
              IF NOT EXISTS (
                  SELECT 1 FROM public."AspNetUsers" destino
                  WHERE destino."Id" = p_usuario AND destino."TenantId" = v_tenant)
              THEN
                RETURN 'cuenta_no_encontrada';
              END IF;

              PERFORM public.app_bloquear_administradores_de_tenant(v_tenant);
              PERFORM pg_advisory_xact_lock(hashtextextended('app.cartera_de_usuario:' || p_usuario::text, 0));


            """;
        var sql = UnaSolaVez(Anterior.ReplaceLineEndings("\n"), candadoAnterior.ReplaceLineEndings("\n"), "");
        migrationBuilder.Sql(UnaSolaVez(sql, cuenta, candados.ReplaceLineEndings("\n") + cuenta));
    }

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql(Anterior);
}
