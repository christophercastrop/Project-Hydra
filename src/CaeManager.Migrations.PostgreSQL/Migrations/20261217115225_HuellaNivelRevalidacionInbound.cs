using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <inheritdoc />
    public partial class HuellaNivelRevalidacionInbound : Migration
    {
        // Ninguna decisión anterior puede recibir una huella inventada ni perder la que la vincula al nivel.
        private const string ExigirTablaVacia = """
            DO $aislamiento$
            BEGIN
                IF current_setting('transaction_isolation') <> 'read committed' THEN
                    RAISE EXCEPTION 'Se requiere READ COMMITTED.' USING ERRCODE = '25000';
                END IF;
            END
            $aislamiento$;
            LOCK TABLE public."DecisionesRevalidacionInbound" IN ACCESS EXCLUSIVE MODE;
            ALTER TABLE ONLY public."DecisionesRevalidacionInbound" NO FORCE ROW LEVEL SECURITY;
            DO $migracion$
            BEGIN
                IF pg_catalog.row_security_active('public."DecisionesRevalidacionInbound"'::regclass)
                   OR EXISTS (SELECT 1 FROM public."DecisionesRevalidacionInbound") THEN
                    RAISE EXCEPTION 'Hay decisiones de revalidación que deben conservar su nivel.' USING ERRCODE = '23514';
                END IF;
            END
            $migracion$;
            ALTER TABLE ONLY public."DecisionesRevalidacionInbound" FORCE ROW LEVEL SECURITY;
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(ExigirTablaVacia);
            migrationBuilder.AddColumn<string>(
                name: "HuellaNivelSha256",
                table: "DecisionesRevalidacionInbound",
                type: "character varying(64)",
                maxLength: 64,
                nullable: false);

            migrationBuilder.AddCheckConstraint(
                name: "CK_DecisionRevalidacion_Nivel",
                table: "DecisionesRevalidacionInbound",
                sql: "\"HuellaNivelSha256\" ~ '^[0-9a-f]{64}$'");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(ExigirTablaVacia);
            migrationBuilder.DropCheckConstraint(
                name: "CK_DecisionRevalidacion_Nivel",
                table: "DecisionesRevalidacionInbound");

            migrationBuilder.DropColumn(
                name: "HuellaNivelSha256",
                table: "DecisionesRevalidacionInbound");
        }
    }
}
