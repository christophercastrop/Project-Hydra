using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations;

public partial class LeePerfilAsignadoYRetirada : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(PropietarioFuncionesInbound.Comprobar);
        migrationBuilder.Sql("""ALTER TABLE public."CorreccionesPerfilTrabajador" ADD COLUMN "Retirada" boolean NOT NULL DEFAULT false;""");
        migrationBuilder.Sql(PerfilAsignadoSql.Crear);
        migrationBuilder.Sql(PerfilAsignadoSql.Permisos);
        migrationBuilder.Sql(RequisitosDePerfil.Crear());
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // El lector anterior tomaría la revisión de retirada por una corrección vigente.
        migrationBuilder.Sql("""
            LOCK TABLE public."CorreccionesPerfilTrabajador" IN ACCESS EXCLUSIVE MODE;
            DO $retiradas$
            BEGIN
                IF pg_catalog.current_setting('transaction_isolation') <> 'read committed' THEN
                    RAISE EXCEPTION 'La reversión requiere READ COMMITTED.' USING ERRCODE = '25000';
                END IF;
                IF pg_catalog.row_security_active('public."CorreccionesPerfilTrabajador"'::regclass) THEN
                    RAISE EXCEPTION 'El migrador debe ver todos los Tenants propietarios.' USING ERRCODE = '42501';
                END IF;
                IF EXISTS (SELECT FROM public."CorreccionesPerfilTrabajador" WHERE "Retirada") THEN
                    RAISE EXCEPTION 'No se pueden perder retiradas de correcciones del Perfil del Trabajador.'
                        USING ERRCODE = '23514';
                END IF;
            END $retiradas$;
            """);
        migrationBuilder.Sql("DROP FUNCTION public.app_inbound_tec_requerimientos_perfil();");
        migrationBuilder.Sql(PerfilAsignadoSql.Borrar);
        migrationBuilder.Sql("""ALTER TABLE public."CorreccionesPerfilTrabajador" DROP COLUMN "Retirada";""");
    }
}
