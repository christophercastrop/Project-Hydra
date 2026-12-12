using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>
    /// B-29, PR 2: <c>EXECUTE</c> a <c>cae_app_runtime</c> sobre las tres funciones <c>SECURITY DEFINER</c> de la Información
    /// del Centro (<see cref="AnadeInformacionCentroConAcuse"/>), ahora que tienen consumidor: <c>LectorInformacionCentroTecEnBase</c>
    /// detrás de <c>ObtenerInformacionCentroTecQuery</c>, <c>DescargarInformacionCentroTecQuery</c> y
    /// <c>AcusarInformacionCentroCommand</c> (regla del 2026-12-08: sin consumidor, sin <c>EXECUTE</c>). Nada más: ni
    /// <c>PUBLIC</c>, ni Soporte TALVEG, ni el aprovisionamiento, y las funciones no cambian. Sin cambios de modelo.
    /// </summary>
    public partial class ConcedeInformacionCentroTec : Migration
    {
        private const string Funciones = """
            public.app_inbound_tec_informacion_centro(),
            public.app_inbound_tec_archivo_informacion_centro(uuid),
            public.app_inbound_tec_acusar_informacion_centro(uuid, text, text)
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql($"GRANT EXECUTE ON FUNCTION {Funciones} TO cae_app_runtime;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql($"REVOKE EXECUTE ON FUNCTION {Funciones} FROM cae_app_runtime;");
        }
    }
}