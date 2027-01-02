using Microsoft.EntityFrameworkCore.Migrations;

namespace CaeManager.Migrations.PostgreSQL.Migrations;

public partial class AnadeToleranciaMensualDias : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "ToleranciaMensualDias",
            table: "ParametrosSistema",
            type: "integer",
            nullable: false,
            defaultValue: 7);
        migrationBuilder.AddCheckConstraint(
            name: "CK_ParametrosSistema_ToleranciaMensualDias",
            table: "ParametrosSistema",
            sql: "\"ToleranciaMensualDias\" > 0");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // El binario anterior no conoce el ordinal mensual. El estado derivado se
        // regenera por Tenant propietario con la regla anterior antes de reabrir.
        migrationBuilder.Sql("""
            DO $mensual$
            BEGIN
                IF NOT EXISTS (SELECT FROM pg_catalog.pg_roles
                                WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                    RAISE EXCEPTION 'La reversión requiere visibilidad de todos los parámetros y estados.'
                        USING ERRCODE = '42501';
                END IF;
                LOCK TABLE public."ParametrosSistema", public."EstadosEntidad", public."EstadosRequisito"
                    IN ACCESS EXCLUSIVE MODE;
                IF EXISTS (SELECT FROM public."ParametrosSistema" WHERE "ToleranciaMensualDias" <> 7) THEN
                    RAISE EXCEPTION 'La reversión perdería una tolerancia mensual personalizada.';
                END IF;
                IF EXISTS (SELECT FROM public."EstadosEntidad" WHERE "Estado" = 9)
                   OR EXISTS (SELECT FROM public."EstadosRequisito" WHERE "EstadoTalveg" = 9) THEN
                    RAISE EXCEPTION 'Quedan estados mensuales incompatibles con la versión anterior.';
                END IF;
            END
            $mensual$;
            """);
        migrationBuilder.DropCheckConstraint(
            name: "CK_ParametrosSistema_ToleranciaMensualDias",
            table: "ParametrosSistema");
        migrationBuilder.DropColumn(name: "ToleranciaMensualDias", table: "ParametrosSistema");
    }
}
