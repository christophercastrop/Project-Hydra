using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations;

/// <summary>
/// Generación de la política de la extensión de navegador por Tenant propietario (decisión del 2026-11-16, #2294).
/// Aditiva: <c>ParametrosSistema."GeneracionPoliticaExtension"</c>, NOT NULL con valor por defecto 0, de modo que todo
/// Tenant propietario existente queda en la generación 0, y un CHECK que rechaza valores negativos. La tabla ya tiene RLS
/// forzada y concesiones de tabla completa: la columna nueva queda cubierta por las mismas, sin tocar políticas.
/// El generador emitiría además un <c>UpdateData</c> de la fila sembrada con el valor que la columna ya recibe al
/// añadirse (0); se omite por redundante. El modelo y el snapshot no cambian por ello.
/// </summary>
public partial class AnadeGeneracionPoliticaExtension : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "GeneracionPoliticaExtension",
            table: "ParametrosSistema",
            type: "integer",
            nullable: false,
            defaultValue: 0);

        migrationBuilder.AddCheckConstraint(
            name: "CK_ParametrosSistema_GeneracionPoliticaExtension",
            table: "ParametrosSistema",
            sql: "\"GeneracionPoliticaExtension\" >= 0");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropCheckConstraint(
            name: "CK_ParametrosSistema_GeneracionPoliticaExtension",
            table: "ParametrosSistema");

        migrationBuilder.DropColumn(
            name: "GeneracionPoliticaExtension",
            table: "ParametrosSistema");
    }
}
