using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>
    /// Aplica el mismo criterio al original que recibe el Tenant TCE y al que cuenta
    /// para la subida del Tenant TEC. Deshacerlo reabre la lectura entre Clientes empresariales.
    /// </summary>
    public partial class FiltraPdfGeneradosPorClienteEmpresarialInbound : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(GeneradosConDatosDeClienteInbound.Crea);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(GeneradosConDatosDeClienteInbound.Quita);
        }
    }
}
