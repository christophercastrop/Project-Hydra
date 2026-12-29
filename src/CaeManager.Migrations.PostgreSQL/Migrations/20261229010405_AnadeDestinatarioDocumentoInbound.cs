using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <inheritdoc />
    public partial class AnadeDestinatarioDocumentoInbound : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "DestinatarioCentroTceId",
                table: "Documentos",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "DestinatarioTenantTceId",
                table: "Documentos",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Documentos_TenantId_DestinatarioTenantTceId",
                table: "Documentos",
                columns: new[] { "TenantId", "DestinatarioTenantTceId" },
                filter: "\"DestinatarioTenantTceId\" IS NOT NULL");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Documentos_DestinatarioCoherente",
                table: "Documentos",
                sql: "(\"DestinatarioTenantTceId\" IS NULL AND \"DestinatarioCentroTceId\" IS NULL) OR (\"DestinatarioTenantTceId\" IS NOT NULL AND \"DestinatarioTenantTceId\" <> \"TenantId\" AND num_nonnulls(\"TrabajadorId\", \"EmpresaId\") = 1)");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Documentos_TodosGenerales",
                table: "Documentos",
                sql: "\"DestinatarioTenantTceId\" IS NULL");

            migrationBuilder.Sql(DestinatarioDocumentoInbound.Crea);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(DestinatarioDocumentoInbound.Quita);

            migrationBuilder.DropIndex(
                name: "IX_Documentos_TenantId_DestinatarioTenantTceId",
                table: "Documentos");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Documentos_DestinatarioCoherente",
                table: "Documentos");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Documentos_TodosGenerales",
                table: "Documentos");

            migrationBuilder.DropColumn(
                name: "DestinatarioCentroTceId",
                table: "Documentos");

            migrationBuilder.DropColumn(
                name: "DestinatarioTenantTceId",
                table: "Documentos");
        }
    }
}
