using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations;

public partial class PurgaCotejosCifInbound : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            ALTER TABLE public."TrazasPurga" DROP CONSTRAINT "CK_TrazasPurga_Purga";
            ALTER TABLE public."TrazasPurga" ADD CONSTRAINT "CK_TrazasPurga_Purga"
                CHECK ("Purga" IN ('IniciosSesion', 'SesionesUsuario', 'RegistrosAuditoria', 'SolicitudesAlta', 'CotejosCifInbound'));

            CREATE FUNCTION public.app_purgar_cotejos_cif_inbound() RETURNS integer
                LANGUAGE plpgsql SECURITY DEFINER
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
            DECLARE
                -- B-07. El calendario de la sesión que pide la purga no puede adelantar el corte.
                v_corte timestamp with time zone := ((pg_catalog.now() AT TIME ZONE 'UTC') - interval '12 months') AT TIME ZONE 'UTC';
                v_filas integer;
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles
                                WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                    RAISE EXCEPTION 'El rol % no evita la RLS: la purga de cotejos de CIF no vería todas las filas', current_user;
                END IF;
                -- Consultante (también sin coincidencia) y Consultado comparten el mismo corte.
                DELETE FROM public."ConsultasCifInbound" WHERE "OcurridoEnUtc" < v_corte;
                GET DIAGNOSTICS v_filas = ROW_COUNT;
                IF v_filas > 0 THEN
                    INSERT INTO public."TrazasPurga" ("Purga", "OcurridaEnUtc", "CorteUtc", "Filas", "Rol")
                    VALUES ('CotejosCifInbound', pg_catalog.clock_timestamp(), v_corte, v_filas,
                            CASE WHEN pg_catalog.current_setting('role') = 'cae_app_runtime'
                                       OR (pg_catalog.current_setting('role') = 'none' AND session_user = 'cae_app_runtime')
                                 THEN 'cae_app_runtime' ELSE 'otro' END);
                END IF;
                RETURN v_filas;
            END;
            $$;
            REVOKE ALL ON FUNCTION public.app_purgar_cotejos_cif_inbound() FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;
            GRANT EXECUTE ON FUNCTION public.app_purgar_cotejos_cif_inbound() TO cae_app_runtime;

            DO $comprobacion$
            BEGIN
                IF NOT EXISTS (
                    SELECT 1 FROM pg_catalog.pg_proc p
                    JOIN pg_catalog.pg_roles r ON r.oid = p.proowner
                    WHERE p.oid = 'public.app_purgar_cotejos_cif_inbound()'::regprocedure
                      AND (r.rolsuper OR r.rolbypassrls)
                      AND pg_catalog.has_table_privilege(p.proowner, 'public."ConsultasCifInbound"', 'SELECT')
                      AND pg_catalog.has_table_privilege(p.proowner, 'public."ConsultasCifInbound"', 'DELETE')
                      AND pg_catalog.has_table_privilege(p.proowner, 'public."TrazasPurga"', 'INSERT')
                      AND pg_catalog.has_function_privilege(
                          (SELECT proowner FROM pg_catalog.pg_proc WHERE oid = 'public.app_purgar_inicios_sesion()'::regprocedure),
                          p.oid, 'EXECUTE')) THEN
                    RAISE EXCEPTION 'La purga diaria no puede borrar los cotejos de CIF y registrar su traza';
                END IF;
            END
            $comprobacion$;
            """);

        // El servicio diario, incluida la versión anterior, sigue recibiendo solo el recuento de inicios.
        var anterior = PurgaIniciosAnterior();
        migrationBuilder.Sql(anterior.Insert(anterior.IndexOf("RETURN v_filas;", StringComparison.Ordinal),
            "PERFORM public.app_purgar_cotejos_cif_inbound();\n        "));
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // Al validar el CHECK anterior PostgreSQL rechaza el Down si ya hay evidencia de esta purga.
        // La transacción conserva entonces tanto la evidencia como las dos funciones.
        migrationBuilder.Sql("""
            ALTER TABLE public."TrazasPurga" DROP CONSTRAINT "CK_TrazasPurga_Purga";
            ALTER TABLE public."TrazasPurga" ADD CONSTRAINT "CK_TrazasPurga_Purga"
                CHECK ("Purga" IN ('IniciosSesion', 'SesionesUsuario', 'RegistrosAuditoria', 'SolicitudesAlta'));
            """);
        migrationBuilder.Sql(PurgaIniciosAnterior());
        migrationBuilder.Sql("DROP FUNCTION public.app_purgar_cotejos_cif_inbound();");
    }

    // Recupera la definición de la migración que introdujo la traza, idéntica en Up y Down.
    private static string PurgaIniciosAnterior()
    {
        const string firma = "CREATE OR REPLACE FUNCTION public.app_purgar_inicios_sesion()";
        const string fin = "$$;";
        var sql = new TrazaPropiaDePurgas().UpOperations.OfType<SqlOperation>().Single().Sql;
        var inicio = sql.IndexOf(firma, StringComparison.Ordinal);
        var cierre = sql.IndexOf(fin, inicio, StringComparison.Ordinal);
        return sql[inicio..(cierre + fin.Length)];
    }
}
