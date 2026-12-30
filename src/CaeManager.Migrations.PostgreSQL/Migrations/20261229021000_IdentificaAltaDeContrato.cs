using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations;

public partial class IdentificaAltaDeContrato : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            ALTER TABLE public."ContratosAcceso"
                ADD COLUMN "OperacionAltaId" uuid,
                ADD COLUMN "PosicionAlta" integer,
                ADD COLUMN "HuellaAlta" character varying(64);
            CREATE UNIQUE INDEX "UX_ContratosAcceso_OperacionAlta"
                ON public."ContratosAcceso" ("TenantId", "OperacionAltaId", "PosicionAlta")
                WHERE "OperacionAltaId" IS NOT NULL;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            -- Sin la clave un reintento tras la vuelta podría duplicar el contrato.
            -- La restricción se elimina junto con las columnas en la misma transacción.
            ALTER TABLE public."ContratosAcceso" ADD CONSTRAINT "CK_Reversion_SinOperacionAlta"
                CHECK ("OperacionAltaId" IS NULL AND "PosicionAlta" IS NULL AND "HuellaAlta" IS NULL);
            DROP INDEX public."UX_ContratosAcceso_OperacionAlta";
            ALTER TABLE public."ContratosAcceso"
                DROP COLUMN "HuellaAlta", DROP COLUMN "PosicionAlta", DROP COLUMN "OperacionAltaId";
            """);
    }
}
