using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <inheritdoc />
    public partial class SubidaOriginalPendienteInbound : Migration
    {
        private static string Disparador(bool conSubida)
        {
            var proteccion = conSubida ? "OR NEW.\"SubidoEnUtc\" IS DISTINCT FROM OLD.\"SubidoEnUtc\"" : "";
            return $$"""
            CREATE OR REPLACE FUNCTION public.pendiente_validacion_inbound_solo_avanza() RETURNS trigger
                LANGUAGE plpgsql
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
            BEGIN
                IF TG_OP = 'INSERT' THEN
                    IF NEW."Estado" IS DISTINCT FROM 'PendienteDeVeredicto' OR NEW."ResueltoEnUtc" IS NOT NULL THEN
                        RAISE EXCEPTION 'La entrada % nace pendiente de veredicto: salir del índice es su transición.', NEW."Id"
                            USING ERRCODE = 'check_violation';
                    END IF;
                    RETURN NEW;
                END IF;
                IF OLD."Estado" IS DISTINCT FROM 'PendienteDeVeredicto' THEN
                    RAISE EXCEPTION 'La entrada % ya salió del índice: la fila ya no cambia.', OLD."Id"
                        USING ERRCODE = 'check_violation';
                END IF;
                IF NEW."Id" IS DISTINCT FROM OLD."Id"
                   OR NEW."TenantId" IS DISTINCT FROM OLD."TenantId"
                   OR NEW."ContratoAccesoId" IS DISTINCT FROM OLD."ContratoAccesoId"
                   OR NEW."DocumentoOrigenId" IS DISTINCT FROM OLD."DocumentoOrigenId"
                   OR NEW."TrabajadorOrigenId" IS DISTINCT FROM OLD."TrabajadorOrigenId"
                   OR NEW."IndexadoEnUtc" IS DISTINCT FROM OLD."IndexadoEnUtc"
                   {{proteccion}}
                THEN
                    RAISE EXCEPTION 'La entrada % no cambia de procedencia: sale del índice y se indexa otra.', OLD."Id"
                        USING ERRCODE = 'check_violation';
                END IF;
                RETURN NEW;
            END;
            $$;
            """;
        }

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "SubidoEnUtc",
                table: "PendientesValidacionInbound",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.Sql(Disparador(conSubida: true));

            migrationBuilder.AddCheckConstraint(
                name: "CK_PendientesValidacionInbound_SubidaNoPosterior",
                table: "PendientesValidacionInbound",
                sql: "\"SubidoEnUtc\" IS NULL OR (isfinite(\"SubidoEnUtc\") AND \"SubidoEnUtc\" <= \"IndexadoEnUtc\")");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddCheckConstraint(
                name: "CK_PendientesValidacionInbound_ReversionSinSubida",
                table: "PendientesValidacionInbound",
                sql: "\"SubidoEnUtc\" IS NULL");
            migrationBuilder.DropCheckConstraint(
                name: "CK_PendientesValidacionInbound_ReversionSinSubida",
                table: "PendientesValidacionInbound");
            migrationBuilder.Sql(Disparador(conSubida: false));

            migrationBuilder.DropCheckConstraint(
                name: "CK_PendientesValidacionInbound_SubidaNoPosterior",
                table: "PendientesValidacionInbound");

            migrationBuilder.DropColumn(
                name: "SubidoEnUtc",
                table: "PendientesValidacionInbound");
        }
    }
}
