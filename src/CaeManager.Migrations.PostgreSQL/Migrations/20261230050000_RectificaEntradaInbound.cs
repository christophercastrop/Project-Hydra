using System;
using Microsoft.EntityFrameworkCore.Migrations;

namespace CaeManager.Migrations.PostgreSQL.Migrations;

public partial class RectificaEntradaInbound : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropCheckConstraint(name: "CK_RegistrosAcceso_TipoValido", table: "RegistrosAcceso");
        migrationBuilder.AddColumn<Guid>(name: "EntradaRectificadaId", table: "RegistrosAcceso", type: "uuid", nullable: true);
        migrationBuilder.AddCheckConstraint(name: "CK_RegistrosAcceso_TipoValido", table: "RegistrosAcceso",
            sql: "(\"Tipo\" IN ('Entrada', 'Salida') AND \"EntradaRectificadaId\" IS NULL)\nOR (\"Tipo\" = 'Rectificacion' AND \"Medio\" = 'Manual' AND \"EntradaRectificadaId\" IS NOT NULL\n    AND \"RegistradoPorUsuarioId\" IS NOT NULL AND \"VeredictoAlRegistrar\" = 'NoAutorizado')");
        migrationBuilder.CreateIndex(name: "UX_RegistrosAcceso_Rectificacion", table: "RegistrosAcceso",
            columns: new[] { "TenantId", "EntradaRectificadaId" }, unique: true,
            filter: "\"EntradaRectificadaId\" IS NOT NULL");
        migrationBuilder.Sql(RectificacionEntradaInbound.Aplicar);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(RectificacionEntradaInbound.Revertir);
        migrationBuilder.DropIndex(name: "UX_RegistrosAcceso_Rectificacion", table: "RegistrosAcceso");
        migrationBuilder.DropCheckConstraint(name: "CK_RegistrosAcceso_TipoValido", table: "RegistrosAcceso");
        migrationBuilder.DropColumn(name: "EntradaRectificadaId", table: "RegistrosAcceso");
        migrationBuilder.AddCheckConstraint(name: "CK_RegistrosAcceso_TipoValido", table: "RegistrosAcceso",
            sql: "\"Tipo\" IN ('Entrada', 'Salida')");
    }
}
