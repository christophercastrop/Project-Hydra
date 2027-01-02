using System;
using Microsoft.EntityFrameworkCore.Migrations;

namespace CaeManager.Migrations.PostgreSQL.Migrations;

/// <summary>
/// EP-6 y CA-17. Aplicar tras revisar los originales históricos y retirar las versiones
/// que no distinguen destinatarios. Los consentimientos anteriores siguen sin Empresa elegida.
/// </summary>
public partial class EligeEmpresaYAdmiteEspecificosInbound : Migration
{
    private const string Tabla = "ConsentimientosLecturaDocumental";
    private const string Indice = "IX_Consentimientos_EmpresaPropia";
    private const string Clave = "FK_Consentimientos_EmpresaPropia";
    private const string Cierre = "CK_Documentos_TodosGenerales";

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>(name: "EmpresaId", table: Tabla, type: "uuid", nullable: true);
        migrationBuilder.CreateIndex(name: Indice, table: Tabla, columns: new[] { "TenantId", "EmpresaId" });
        migrationBuilder.AddForeignKey(
            name: Clave, table: Tabla, columns: new[] { "TenantId", "EmpresaId" },
            principalTable: "Empresas", principalColumns: new[] { "TenantId", "Id" },
            onDelete: ReferentialAction.Restrict);

        migrationBuilder.Sql(EleccionEmpresaInbound.Cambiar(revertir: false));
        migrationBuilder.DropCheckConstraint(name: Cierre, table: "Documentos");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // La regla anterior expondría automáticamente la única Empresa viva incluso sin elección.
        migrationBuilder.Sql(PropietarioFuncionesInbound.Comprobar + "\n" + """
            LOCK TABLE public."Documentos", public."ConsentimientosLecturaDocumental" IN ACCESS EXCLUSIVE MODE;
            DO $guarda$
            BEGIN
                IF EXISTS (SELECT FROM public."Documentos" WHERE "DestinatarioTenantTceId" IS NOT NULL) THEN
                    RAISE EXCEPTION 'No se puede cerrar la subida mientras existan específicos';
                END IF;
                IF EXISTS (SELECT FROM public."ConsentimientosLecturaDocumental"
                           WHERE "EmpresaId" IS NOT NULL OR "RevocadoEnUtc" IS NULL) THEN
                    RAISE EXCEPTION 'La reversión perdería la elección de Empresa o cambiaría una autorización vigente';
                END IF;
            END
            $guarda$;
            """);
        migrationBuilder.AddCheckConstraint(name: Cierre, table: "Documentos", sql: "\"DestinatarioTenantTceId\" IS NULL");
        migrationBuilder.Sql(EleccionEmpresaInbound.Cambiar(revertir: true));
        migrationBuilder.DropForeignKey(name: Clave, table: Tabla);
        migrationBuilder.DropIndex(name: Indice, table: Tabla);
        migrationBuilder.DropColumn(name: "EmpresaId", table: Tabla);
    }
}
