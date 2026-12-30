using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations;

public partial class RetiraLecturasIniciales : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            REVOKE EXECUTE ON FUNCTION public.app_inbound_documentos_autorizados(uuid) FROM cae_app_runtime;
            REVOKE EXECUTE ON FUNCTION public.app_inbound_tec_veredictos() FROM cae_app_runtime;
            DO $$
            BEGIN
                IF has_function_privilege('cae_app_runtime','public.app_inbound_documentos_autorizados(uuid)','EXECUTE')
                   OR has_function_privilege('cae_app_runtime','public.app_inbound_tec_veredictos()','EXECUTE') THEN
                    RAISE EXCEPTION 'Queda un permiso heredado de lectura v1';
                END IF;
            END $$;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            GRANT EXECUTE ON FUNCTION public.app_inbound_documentos_autorizados(uuid) TO cae_app_runtime;
            GRANT EXECUTE ON FUNCTION public.app_inbound_tec_veredictos() TO cae_app_runtime;
            """);
    }
}
