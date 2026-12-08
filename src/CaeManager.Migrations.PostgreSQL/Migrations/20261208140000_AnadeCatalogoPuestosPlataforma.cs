using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <inheritdoc />
    public partial class AnadeCatalogoPuestosPlataforma : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "CatalogoPuestos",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Codigo = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    Nombre = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Activo = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CatalogoPuestos", x => x.Id);
                    table.CheckConstraint("CK_CatalogoPuestos_CodigoFormato", "\"Codigo\" ~ '^[a-z0-9]+(-[a-z0-9]+)*$'");
                });

            migrationBuilder.CreateTable(
                name: "CatalogoReglasPuestoRequisito",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    PuestoId = table.Column<Guid>(type: "uuid", nullable: false),
                    RequisitoId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CatalogoReglasPuestoRequisito", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CatalogoReglasPuestoRequisito_CatalogoPuestos_PuestoId",
                        column: x => x.PuestoId,
                        principalTable: "CatalogoPuestos",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CatalogoReglasPuestoRequisito_CatalogoRequisitosBase_Requis~",
                        column: x => x.RequisitoId,
                        principalTable: "CatalogoRequisitosBase",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_CatalogoPuestos_Codigo",
                table: "CatalogoPuestos",
                column: "Codigo",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CatalogoReglasPuestoRequisito_PuestoId_RequisitoId",
                table: "CatalogoReglasPuestoRequisito",
                columns: new[] { "PuestoId", "RequisitoId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CatalogoReglasPuestoRequisito_RequisitoId",
                table: "CatalogoReglasPuestoRequisito",
                column: "RequisitoId");

            // Catálogo de puestos de Plataforma (IN-43, D-5): global, el mismo para todos los Tenants, sin TenantId ni
            // RLS, como el resto del catálogo base de 20261114020222_AnadeCatalogoBasePlataforma. Es la excepción a RLS
            // documentada en CoberturaRlsDelModeloTests.CatalogoBaseDePlataformaSinRls. Lo protege el privilegio: el
            // runtime solo lo lee, y soporte, aprovisionamiento y PUBLIC no tienen nada. Ningún rol de la aplicación
            // lo escribe. Sin datos: el catálogo queda vacío hasta que el técnico de PRL proponga el contenido (D-5).
            migrationBuilder.Sql("""
                REVOKE ALL ON TABLE public."CatalogoPuestos", public."CatalogoReglasPuestoRequisito"
                    FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
                GRANT SELECT ON TABLE public."CatalogoPuestos", public."CatalogoReglasPuestoRequisito"
                    TO cae_app_runtime;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "CatalogoReglasPuestoRequisito");

            migrationBuilder.DropTable(
                name: "CatalogoPuestos");
        }
    }
}
