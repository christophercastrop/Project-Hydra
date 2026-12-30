using Microsoft.EntityFrameworkCore.Migrations;

namespace CaeManager.Migrations.PostgreSQL.Migrations;

public partial class ViaDeAltaCentro : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
        => migrationBuilder.AddColumn<int>(
            name: "ViaAlta",
            table: "Centros",
            type: "integer",
            nullable: true);

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // La vía no se deduce de la pareja de Empresas, tampoco tras una baja lógica.
        migrationBuilder.Sql(PropietarioFuncionesInbound.Comprobar + "\n" + """
            LOCK TABLE public."Centros" IN ACCESS EXCLUSIVE MODE;
            DO $via$
            BEGIN
                IF EXISTS (SELECT FROM public."Centros" WHERE "ViaAlta" IS NOT NULL) THEN
                    RAISE EXCEPTION 'La reversión perdería la vía de alta de Centros de Trabajo.';
                END IF;
            END
            $via$;
            """);
        migrationBuilder.DropColumn(name: "ViaAlta", schema: "public", table: "Centros");
    }
}
