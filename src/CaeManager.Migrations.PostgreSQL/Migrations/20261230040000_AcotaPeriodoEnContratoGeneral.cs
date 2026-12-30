using System;
using Microsoft.EntityFrameworkCore.Migrations;

namespace CaeManager.Migrations.PostgreSQL.Migrations;

public partial class AcotaPeriodoEnContratoGeneral : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(PropietarioFuncionesInbound.Comprobar);
        migrationBuilder.AddColumn<DateOnly>(name: "FinGeneralSiAcotado", table: "ContratosAcceso", type: "date", nullable: true);
        migrationBuilder.AddColumn<DateOnly>(name: "InicioGeneralSiAcotado", table: "ContratosAcceso", type: "date", nullable: true);
        migrationBuilder.AddCheckConstraint(name: "CK_ContratosAcceso_PeriodoEnGeneral", table: "ContratosAcceso",
            sql: "(\"InicioGeneralSiAcotado\" IS NULL AND \"FinGeneralSiAcotado\" IS NULL)\nOR (\"ContratoGeneralId\" IS NOT NULL AND \"InicioGeneralSiAcotado\" IS NOT NULL\n    AND \"FechaInicio\" >= \"InicioGeneralSiAcotado\" AND \"FechaFin\" IS NOT NULL\n    AND (\"FinGeneralSiAcotado\" IS NULL OR \"FechaFin\" <= \"FinGeneralSiAcotado\"))");
        migrationBuilder.Sql(ExclusionPeriodoEnGeneral.Aplicar);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(PropietarioFuncionesInbound.Comprobar);
        migrationBuilder.Sql(ExclusionPeriodoEnGeneral.Revertir);
        migrationBuilder.DropCheckConstraint(name: "CK_ContratosAcceso_PeriodoEnGeneral", table: "ContratosAcceso");
        migrationBuilder.DropColumn(name: "InicioGeneralSiAcotado", table: "ContratosAcceso");
        migrationBuilder.DropColumn(name: "FinGeneralSiAcotado", table: "ContratosAcceso");
    }
}
