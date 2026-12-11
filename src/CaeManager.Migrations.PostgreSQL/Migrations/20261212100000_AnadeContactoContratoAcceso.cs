using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>
    /// B-06 y B-08: el contacto de la Empresa contratista del alta de un contrato de acceso (nombre y correo), en
    /// <c>ContratosAcceso</c>. DECISION_LOG 2026-11-13: el contacto es obligatorio en el alta; el contrato de B-08 (opción A) lo
    /// guarda en el contrato de acceso y no en la Empresa contraparte, y es a quien se invita al alta cuando ninguna
    /// organización de TALVEG tiene el CIF de la Empresa contratista.
    ///
    /// <para>
    /// Aditiva y compatible con la ranura anterior del relevo azul/verde: las dos columnas admiten nulos (los contratos ya
    /// dados de alta no tienen contacto, y no se rellenan), y la ranura anterior, que no las conoce, da de alta contratos con
    /// las dos a NULL, que el CHECK admite. El CHECK exige el contacto entero o nada, y nunca en blanco; que sea obligatorio en
    /// las altas nuevas lo exige la aplicación (<c>CrearContratoAccesoCommand</c>), no la base, por esa misma ranura.
    /// </para>
    ///
    /// <para>
    /// Sin cambio de concesiones: <c>cae_app_runtime</c> tiene SELECT, INSERT y UPDATE de tabla sobre <c>ContratosAcceso</c>
    /// (migración <c>AnadeContratosAcceso</c>), que alcanza a las columnas nuevas, y la RLS de la tabla no cambia. Ninguna
    /// función <c>app_inbound_*</c> de lectura entre Tenants las devuelve: el Tenant TEC no lee el contacto que puso el Tenant
    /// TCE. El valor no llega en claro a <c>RegistrosAuditoria</c> (<c>IPropiedadesSensiblesAuditoria</c> de
    /// <c>ContratoAcceso</c>).
    /// </para>
    /// </summary>
    public partial class AnadeContactoContratoAcceso : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ContactoCorreo",
                table: "ContratosAcceso",
                type: "character varying(254)",
                maxLength: 254,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ContactoNombre",
                table: "ContratosAcceso",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_ContratosAcceso_ContactoCompleto",
                table: "ContratosAcceso",
                sql: "(\"ContactoNombre\" IS NULL) = (\"ContactoCorreo\" IS NULL) AND (\"ContactoNombre\" IS NULL OR \"ContactoNombre\" ~ '[^[:space:]]') AND (\"ContactoCorreo\" IS NULL OR \"ContactoCorreo\" ~ '[^[:space:]]')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_ContratosAcceso_ContactoCompleto",
                table: "ContratosAcceso");

            migrationBuilder.DropColumn(
                name: "ContactoCorreo",
                table: "ContratosAcceso");

            migrationBuilder.DropColumn(
                name: "ContactoNombre",
                table: "ContratosAcceso");
        }
    }
}
