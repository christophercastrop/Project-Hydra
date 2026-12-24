using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <inheritdoc />
    public partial class AnadeEscrituraTrabajadoresPorTce : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "AsignadaPorTenantTce",
                table: "AsignacionesTrabajadorContratoAcceso",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "AltasTrabajadorPorTce",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TrabajadorId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantTceId = table.Column<Guid>(type: "uuid", nullable: false),
                    ContratoAccesoId = table.Column<Guid>(type: "uuid", nullable: false),
                    CreadaEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AltasTrabajadorPorTce", x => x.Id);
                    table.CheckConstraint("CK_AltasTrabajadorPorTce_TceAjeno", "\"TenantTceId\" <> \"TenantId\"");
                    table.ForeignKey(
                        name: "FK_AltasTrabajadorPorTce_Trabajadores_TenantId_TrabajadorId",
                        columns: x => new { x.TenantId, x.TrabajadorId },
                        principalTable: "Trabajadores",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_RegistrosAuditoria_TrabajadorNoGuardado_UsuarioId_FechaUtc",
                table: "RegistrosAuditoria",
                columns: new[] { "UsuarioId", "FechaUtc" },
                filter: "\"Accion\" = 'TrabajadorNoGuardado'");

            migrationBuilder.AddCheckConstraint(
                name: "CK_AsignacionesTrabajadorContrato_Procedencia",
                table: "AsignacionesTrabajadorContratoAcceso",
                sql: "\"AsignadaPorTenantTce\" = (\"AsignadaPorUsuarioId\" = '00000000-0000-0000-0000-000000000000')");

            migrationBuilder.CreateIndex(
                name: "IX_AltasTrabajadorPorTce_Contrato",
                table: "AltasTrabajadorPorTce",
                columns: new[] { "TenantId", "ContratoAccesoId" });

            migrationBuilder.CreateIndex(
                name: "IX_AltasTrabajadorPorTce_Trabajador",
                table: "AltasTrabajadorPorTce",
                columns: new[] { "TenantId", "TrabajadorId" },
                unique: true);

            migrationBuilder.Sql(EscrituraTrabajadoresPorTce.Protege);
            migrationBuilder.Sql(EscrituraTrabajadoresPorTce.Crea);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(EscrituraTrabajadoresPorTce.Quita);
            migrationBuilder.Sql(EscrituraTrabajadoresPorTce.Desprotege);

            migrationBuilder.DropTable(
                name: "AltasTrabajadorPorTce");

            migrationBuilder.DropIndex(
                name: "IX_RegistrosAuditoria_TrabajadorNoGuardado_UsuarioId_FechaUtc",
                table: "RegistrosAuditoria");

            migrationBuilder.DropCheckConstraint(
                name: "CK_AsignacionesTrabajadorContrato_Procedencia",
                table: "AsignacionesTrabajadorContratoAcceso");

            migrationBuilder.DropColumn(
                name: "AsignadaPorTenantTce",
                table: "AsignacionesTrabajadorContratoAcceso");
        }
    }
}
