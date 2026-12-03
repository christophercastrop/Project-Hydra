using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>
    /// «Incluir» como plantilla (decisión de B-15b del 2026-12-03): un ajuste de inclusión en <c>AjustesRequisitoContrato</c>
    /// lleva el bloqueo de pago (<c>BloqueaPago</c>, IN-06), el ámbito del documento (<c>AmbitoDocumento</c>, CA-15 a CA-17)
    /// y el criterio de validación (<c>Criterio</c>), con los mismos tipos, valores y tope que en <c>RequisitosPlantilla</c>.
    /// <para>
    /// Las tres columnas son nullable porque una modificación no las lleva: <c>CK_AjustesRequisitoContrato_AtributosDeInclusion</c>
    /// exige el bloqueo de pago y el ámbito en una inclusión y los prohíbe en una modificación, y el criterio, opcional, solo
    /// cabe en una inclusión. <c>CK_AjustesRequisitoContrato_AmbitoDocumento</c> repite el enum. Sin valor por defecto: una
    /// inclusión anterior no recibe un bloqueo de pago ni un ámbito inventados. Si ya hubiera alguna (ningún Command escribe
    /// inclusiones todavía), la migración se detiene en vez de rellenarla, y el CHECK lo rechazaría igualmente.
    /// </para>
    /// <para>
    /// RLS y privilegios: la política <c>aislamiento_tenant</c> de <c>AnadeEsquemaRequisitosB15</c> cubre las columnas
    /// nuevas sin cambios, y el SELECT e INSERT de <c>cae_app_runtime</c> son de tabla. El UPDATE es por columna, así que se
    /// concede sobre las tres nuevas, que son editables (<c>AjusteRequisitoContrato.EditarInclusion</c>); Soporte y
    /// aprovisionamiento siguen sin tocar la tabla.
    /// </para>
    /// <para>
    /// Compatible con la ranura anterior mientras drena: no lee las columnas nuevas y no escribe inclusiones. Down las borra
    /// con sus CHECK y su privilegio.
    /// </para>
    /// </summary>
    public partial class AnadeAtributosPlantillaAInclusionB15b : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "AmbitoDocumento",
                table: "AjustesRequisitoContrato",
                type: "character varying(30)",
                maxLength: 30,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "BloqueaPago",
                table: "AjustesRequisitoContrato",
                type: "boolean",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Criterio",
                table: "AjustesRequisitoContrato",
                type: "character varying(600)",
                maxLength: 600,
                nullable: true);

            // Falla cerrado: una inclusión ya guardada no recibe un bloqueo de pago ni un ámbito por defecto.
            migrationBuilder.Sql("""
                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM public."AjustesRequisitoContrato" WHERE "Clase" = 'Incluir') THEN
                        RAISE EXCEPTION 'Hay inclusiones en AjustesRequisitoContrato sin bloqueo de pago ni ámbito del documento: complétalas antes de esta migración, sin valores por defecto.';
                    END IF;
                END
                $$;
                """);

            migrationBuilder.AddCheckConstraint(
                name: "CK_AjustesRequisitoContrato_AmbitoDocumento",
                table: "AjustesRequisitoContrato",
                sql: "\"AmbitoDocumento\" IN ('GeneralTec', 'EspecificoTce', 'EspecificoCentro')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_AjustesRequisitoContrato_AtributosDeInclusion",
                table: "AjustesRequisitoContrato",
                sql: "(\"Clase\" = 'Incluir') = (\"BloqueaPago\" IS NOT NULL) AND (\"Clase\" = 'Incluir') = (\"AmbitoDocumento\" IS NOT NULL) AND (\"Clase\" = 'Incluir' OR \"Criterio\" IS NULL)");

            // El UPDATE del runtime es por columna (AnadeEsquemaRequisitosB15): las nuevas no lo heredan.
            migrationBuilder.Sql("""
                GRANT UPDATE ("BloqueaPago", "AmbitoDocumento", "Criterio")
                    ON TABLE public."AjustesRequisitoContrato" TO cae_app_runtime;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                REVOKE UPDATE ("BloqueaPago", "AmbitoDocumento", "Criterio")
                    ON TABLE public."AjustesRequisitoContrato" FROM cae_app_runtime;
                """);

            migrationBuilder.DropCheckConstraint(
                name: "CK_AjustesRequisitoContrato_AmbitoDocumento",
                table: "AjustesRequisitoContrato");

            migrationBuilder.DropCheckConstraint(
                name: "CK_AjustesRequisitoContrato_AtributosDeInclusion",
                table: "AjustesRequisitoContrato");

            migrationBuilder.DropColumn(
                name: "AmbitoDocumento",
                table: "AjustesRequisitoContrato");

            migrationBuilder.DropColumn(
                name: "BloqueaPago",
                table: "AjustesRequisitoContrato");

            migrationBuilder.DropColumn(
                name: "Criterio",
                table: "AjustesRequisitoContrato");
        }
    }
}
