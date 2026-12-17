using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <inheritdoc />
    public partial class PlazoRegistrosAccesoInbound : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_CambiosConfiguracionInbound_Ajuste",
                table: "CambiosConfiguracionInbound");

            migrationBuilder.DropCheckConstraint(
                name: "CK_CambiosConfiguracionInbound_ValoresDelAjuste",
                table: "CambiosConfiguracionInbound");

            migrationBuilder.AddColumn<int>(
                name: "PlazoRegistrosAccesoDias",
                table: "ConfiguracionesInboundTenant",
                type: "integer",
                nullable: true);

            migrationBuilder.Sql("""
                GRANT UPDATE ("PlazoRegistrosAccesoDias") ON TABLE public."ConfiguracionesInboundTenant" TO cae_app_runtime;
                """);

            migrationBuilder.AddCheckConstraint(
                name: "CK_ConfiguracionesInboundTenant_PlazoRegistrosAcceso",
                table: "ConfiguracionesInboundTenant",
                sql: "\"PlazoRegistrosAccesoDias\" > 0");

            migrationBuilder.AddCheckConstraint(
                name: "CK_CambiosConfiguracionInbound_Ajuste",
                table: "CambiosConfiguracionInbound",
                sql: "\"Ajuste\" IN ('C-1', 'C-2', 'C-3', 'C-4', 'C-5', 'C-6', 'C-7', 'C-8', 'C-9', 'C-10', 'AltaPorCif', 'AltaSubcontratacion', 'PlazoRegistrosAccesoDias')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_CambiosConfiguracionInbound_ValoresDelAjuste",
                table: "CambiosConfiguracionInbound",
                sql: "CASE WHEN \"Ajuste\" = 'AltaPorCif' THEN \"ValorAnterior\" IN ('ConAceptacion', 'Automatica') AND \"ValorNuevo\" IN ('ConAceptacion', 'Automatica') WHEN \"Ajuste\" = 'AltaSubcontratacion' THEN \"ValorAnterior\" IN ('RequiereConfirmacion', 'Directa') AND \"ValorNuevo\" IN ('RequiereConfirmacion', 'Directa') WHEN \"Ajuste\" = 'PlazoRegistrosAccesoDias' THEN (CASE WHEN \"ValorAnterior\" ~ '^[1-9][0-9]{0,9}$' THEN \"ValorAnterior\"::bigint <= 2147483647 ELSE \"ValorAnterior\" = 'SinConfigurar' END) AND (CASE WHEN \"ValorNuevo\" ~ '^[1-9][0-9]{0,9}$' THEN \"ValorNuevo\"::bigint <= 2147483647 ELSE \"ValorNuevo\" = 'SinConfigurar' END) ELSE \"ValorAnterior\" IN ('Apagada', 'SoloProponer', 'Activa') AND \"ValorNuevo\" IN ('Apagada', 'SoloProponer', 'Activa') END");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $aislamiento$
                BEGIN
                    IF current_setting('transaction_isolation') <> 'read committed' THEN
                        RAISE EXCEPTION 'La reversión requiere READ COMMITTED.' USING ERRCODE = '25000';
                    END IF;
                END
                $aislamiento$;
                LOCK TABLE public."ConfiguracionesInboundTenant", public."CambiosConfiguracionInbound" IN ACCESS EXCLUSIVE MODE;
                ALTER TABLE ONLY public."ConfiguracionesInboundTenant" NO FORCE ROW LEVEL SECURITY;
                ALTER TABLE ONLY public."CambiosConfiguracionInbound" NO FORCE ROW LEVEL SECURITY;
                DO $migracion$
                BEGIN
                    IF pg_catalog.row_security_active('public."ConfiguracionesInboundTenant"'::regclass)
                       OR pg_catalog.row_security_active('public."CambiosConfiguracionInbound"'::regclass)
                       OR EXISTS (SELECT 1 FROM public."ConfiguracionesInboundTenant" WHERE "PlazoRegistrosAccesoDias" IS NOT NULL)
                       OR EXISTS (SELECT 1 FROM public."CambiosConfiguracionInbound" WHERE "Ajuste" = 'PlazoRegistrosAccesoDias') THEN
                        RAISE EXCEPTION 'No se puede descartar el plazo de conservación de registros de acceso ni su historial.' USING ERRCODE = '23514';
                    END IF;
                END
                $migracion$;
                ALTER TABLE ONLY public."ConfiguracionesInboundTenant" FORCE ROW LEVEL SECURITY;
                ALTER TABLE ONLY public."CambiosConfiguracionInbound" FORCE ROW LEVEL SECURITY;
                REVOKE UPDATE ("PlazoRegistrosAccesoDias") ON TABLE public."ConfiguracionesInboundTenant" FROM cae_app_runtime;
                """.ReplaceLineEndings("\n"));

            migrationBuilder.DropCheckConstraint(
                name: "CK_ConfiguracionesInboundTenant_PlazoRegistrosAcceso",
                table: "ConfiguracionesInboundTenant");

            migrationBuilder.DropCheckConstraint(
                name: "CK_CambiosConfiguracionInbound_Ajuste",
                table: "CambiosConfiguracionInbound");

            migrationBuilder.DropCheckConstraint(
                name: "CK_CambiosConfiguracionInbound_ValoresDelAjuste",
                table: "CambiosConfiguracionInbound");

            migrationBuilder.DropColumn(
                name: "PlazoRegistrosAccesoDias",
                table: "ConfiguracionesInboundTenant");

            migrationBuilder.AddCheckConstraint(
                name: "CK_CambiosConfiguracionInbound_Ajuste",
                table: "CambiosConfiguracionInbound",
                sql: "\"Ajuste\" IN ('C-1', 'C-2', 'C-3', 'C-4', 'C-5', 'C-6', 'C-7', 'C-8', 'C-9', 'C-10', 'AltaPorCif', 'AltaSubcontratacion')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_CambiosConfiguracionInbound_ValoresDelAjuste",
                table: "CambiosConfiguracionInbound",
                sql: "CASE WHEN \"Ajuste\" = 'AltaPorCif' THEN \"ValorAnterior\" IN ('ConAceptacion', 'Automatica') AND \"ValorNuevo\" IN ('ConAceptacion', 'Automatica') WHEN \"Ajuste\" = 'AltaSubcontratacion' THEN \"ValorAnterior\" IN ('RequiereConfirmacion', 'Directa') AND \"ValorNuevo\" IN ('RequiereConfirmacion', 'Directa') ELSE \"ValorAnterior\" IN ('Apagada', 'SoloProponer', 'Activa') AND \"ValorNuevo\" IN ('Apagada', 'SoloProponer', 'Activa') END");
        }
    }
}
