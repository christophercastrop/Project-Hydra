using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>
    /// B-2 (D12, DECISION_LOG del 2026-12-12): la salida se acepta siempre, su hora efectiva nunca es anterior a la de la
    /// entrada abierta y lleva la marca de hora corregida. <c>HoraCorregida</c> dice que la hora recibida para la salida era
    /// anterior a la de su entrada y que <c>OcurridoEnUtc</c> se ajustó a la de esta; <c>RegistradoEnUtc</c> conserva la hora
    /// del servidor. Las filas existentes quedan sin corregir (<c>false</c>), que es lo que eran.
    /// <para>
    /// <b>Ranura anterior del relevo azul/verde.</b> Solo se añade una columna con valor por defecto en la base: el alta de la
    /// ranura anterior, que no la conoce, la deja en <c>false</c>. Los privilegios de <c>RegistrosAcceso</c> son por tabla
    /// (<c>SELECT</c> e <c>INSERT</c> para <c>cae_app_runtime</c>) y alcanzan a la columna nueva; RLS no cambia. Mientras
    /// dure el relevo, la ranura anterior no desempata por la marca: si una salida corregida se registró con una hora del
    /// servidor anterior a la de su entrada, la ve detrás de esa entrada y sigue tratando al Trabajador como presente. <b>Down</b>
    /// quita la columna y con ella la marca: las horas efectivas ya ajustadas se quedan como están.
    /// </para>
    /// </summary>
    public partial class AnadeHoraCorregidaRegistroAcceso : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "HoraCorregida",
                table: "RegistrosAcceso",
                type: "boolean",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "HoraCorregida",
                table: "RegistrosAcceso");
        }
    }
}