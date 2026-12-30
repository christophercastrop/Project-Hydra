using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations;

public partial class LeeEquivalenciasPorNivel : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(PropietarioFuncionesInbound.Comprobar);
        migrationBuilder.Sql(VeredictosTecConEquivalenciasSql.Crear);
        migrationBuilder.Sql(VeredictosTecConEquivalenciasSql.Permisos);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(VeredictosTecConEquivalenciasSql.Borrar);
    }
}
