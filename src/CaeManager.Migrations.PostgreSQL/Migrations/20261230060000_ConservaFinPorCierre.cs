using System;
using Microsoft.EntityFrameworkCore.Migrations;

namespace CaeManager.Migrations.PostgreSQL.Migrations;

public partial class ConservaFinPorCierre : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateOnly>(name: "FinPorCierre", table: "AsignacionesTrabajadorContratoAcceso", type: "date", nullable: true);
        migrationBuilder.Sql(FinAsignacionesPorCierre.Aplicar);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(FinAsignacionesPorCierre.Revertir);
        migrationBuilder.DropColumn(name: "FinPorCierre", table: "AsignacionesTrabajadorContratoAcceso");
    }
}
