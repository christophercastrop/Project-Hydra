using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>
    /// IN-43b, PR 2a: <c>cae_app_runtime</c> ejecuta <c>app_inbound_perfiles_del_contrato</c>, la lectura del perfil del
    /// Trabajador por el Tenant TCE de <see cref="AnadeLecturaPerfilesDelContratoInbound"/>, que nació sin <c>EXECUTE</c>
    /// para ningún rol de aplicación. El permiso llega en la misma PR que su único llamante, <c>LectorPerfilesInboundEnBase</c>,
    /// que rechaza toda transacción del llamante (el rollback borraría la traza, DN-c) y lo vigilan
    /// <c>LectorPerfilesInboundFueraDeTransaccionTests</c> y <c>ConsumidoresDelLectorInboundAcotadosTests</c>.
    /// <para>
    /// Solo el permiso: ni la función ni su cuerpo cambian, y ningún otro rol (soporte, aprovisionamiento, PUBLIC) lo recibe.
    /// <b>Ranura anterior.</b> No llama a la función; el permiso no le cambia nada. <b>Down</b> lo retira y deja la función
    /// como la dejó <see cref="AnadeLecturaPerfilesDelContratoInbound"/>.
    /// </para>
    /// </summary>
    public partial class ConcedeLecturaPerfilesDelContratoAlRuntime : Migration
    {
        public const string Concede =
            "GRANT EXECUTE ON FUNCTION public.app_inbound_perfiles_del_contrato(uuid) TO cae_app_runtime;";

        public const string Retira =
            "REVOKE EXECUTE ON FUNCTION public.app_inbound_perfiles_del_contrato(uuid) FROM cae_app_runtime;";

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(Concede);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(Retira);
        }
    }
}
