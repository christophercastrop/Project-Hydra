using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <inheritdoc />
    public partial class AnadeLecturaIndicePendientesInbound : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(PropietarioFuncionesInbound.Comprobar);

            migrationBuilder.DropCheckConstraint(
                name: "CK_AccesosLecturaInbound_DocumentoSegunTipo",
                table: "AccesosLecturaInbound");

            migrationBuilder.AlterColumn<Guid>(
                name: "UsuarioId",
                table: "AccesosLecturaInbound",
                type: "uuid",
                nullable: true,
                oldClrType: typeof(Guid),
                oldType: "uuid");

            migrationBuilder.AddCheckConstraint(
                name: "CK_AccesosLecturaInbound_DocumentoSegunTipo",
                table: "AccesosLecturaInbound",
                sql: "(\"Tipo\" IN ('Listado', 'Perfiles', 'Asignaciones', 'IndicePendientes', 'EntregasSinDecidir') AND \"DocumentoId\" IS NULL) OR (\"Tipo\" = 'Apertura' AND \"DocumentoId\" IS NOT NULL)");

            migrationBuilder.AddCheckConstraint(
                name: "CK_AccesosLecturaInbound_UsuarioSegunTipo",
                table: "AccesosLecturaInbound",
                sql: "(\"Tipo\" IN ('IndicePendientes', 'EntregasSinDecidir')) = (\"UsuarioId\" IS NULL)");

            migrationBuilder.Sql(CreaFuncion);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(NegarDownConTrazas);
            migrationBuilder.Sql(QuitaFuncion);

            migrationBuilder.DropCheckConstraint(
                name: "CK_AccesosLecturaInbound_DocumentoSegunTipo",
                table: "AccesosLecturaInbound");

            migrationBuilder.DropCheckConstraint(
                name: "CK_AccesosLecturaInbound_UsuarioSegunTipo",
                table: "AccesosLecturaInbound");

            migrationBuilder.AlterColumn<Guid>(
                name: "UsuarioId",
                table: "AccesosLecturaInbound",
                type: "uuid",
                nullable: false,
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_AccesosLecturaInbound_DocumentoSegunTipo",
                table: "AccesosLecturaInbound",
                sql: "(\"Tipo\" IN ('Listado', 'Perfiles', 'Asignaciones') AND \"DocumentoId\" IS NULL) OR (\"Tipo\" = 'Apertura' AND \"DocumentoId\" IS NOT NULL)");
        }
    }
}
