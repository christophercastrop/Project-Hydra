using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <inheritdoc />
    public partial class AnadeCorreccionEvidenciasInbound : Migration
    {
        // El cupo cuenta las asignaciones confirmadas aunque el periodo laboral o la baja de
        // la Empresa impidan hoy la entrada. Conservar íntegra la lectura firmada anterior.
        private static string CrearLecturaDeCupo => LecturaInboundPorParticipacion.UnaSolaVez(
            AlineaCierreRealLecturasInboundConAptitud.AsignacionesTceAlineada,
            "CREATE OR REPLACE FUNCTION public.app_inbound_tce_asignaciones_confirmadas(",
            "CREATE FUNCTION public.app_inbound_tce_asignaciones_confirmadas_para_cupo(") + "\n" + """
            REVOKE ALL ON FUNCTION public.app_inbound_tce_asignaciones_confirmadas_para_cupo(uuid, uuid, uuid)
                FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;
            GRANT EXECUTE ON FUNCTION public.app_inbound_tce_asignaciones_confirmadas_para_cupo(uuid, uuid, uuid) TO cae_app_runtime;
            """;

        private const string SinArchivo = "AND NOT d.\"EsRenuncia\"";
        private const string ConArchivo = SinArchivo + " AND d.\"ArchivoUrl\" IS NOT NULL";

        // Reescritura por texto, como CopiaCertificadoAptitudInbound.
        private static string Reescritura(string antes, string despues) => $$"""
            DO $migracion$
            DECLARE
                funcion regprocedure := 'public.app_inbound_documentos_del_contrato(uuid, uuid, uuid, uuid)'::regprocedure;
                definicion text := pg_catalog.pg_get_functiondef(funcion);
                antes text := '{{antes}}';
            BEGIN
                IF (length(definicion) - length(replace(definicion, antes, ''))) / length(antes) <> 1 THEN
                    RAISE EXCEPTION 'No se puede reescribir de forma inequívoca la función %: se esperaba una sola vez «%».', funcion, antes;
                END IF;
                EXECUTE replace(definicion, antes, '{{despues}}');
            END
            $migracion$;
            """.ReplaceLineEndings("\n");

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(PropietarioFuncionesInbound.Comprobar);

            migrationBuilder.DropIndex(
                name: "IX_EvidenciasInbound_TenantId_Contrato_DocumentoOrigen",
                table: "EvidenciasInbound");

            migrationBuilder.DropCheckConstraint(
                name: "CK_EvidenciasInbound_ArchivoSegunConclusion",
                table: "EvidenciasInbound");

            migrationBuilder.AddColumn<Guid>(
                name: "CorrigeEvidenciaId",
                table: "EvidenciasInbound",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddUniqueConstraint(
                name: "AK_EvidenciasInbound_TenantId_Id",
                table: "EvidenciasInbound",
                columns: new[] { "TenantId", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_EvidenciasInbound_TenantId_Contrato_DocumentoOrigen",
                table: "EvidenciasInbound",
                columns: new[] { "TenantId", "ContratoAccesoId", "DocumentoOrigenId", "EsRevalidacionPorCorte", "CorrigeEvidenciaId" },
                unique: true)
                .Annotation("Npgsql:NullsDistinct", false);

            migrationBuilder.CreateIndex(
                name: "UX_EvidenciasInbound_CorrigeEvidencia",
                table: "EvidenciasInbound",
                columns: new[] { "TenantId", "CorrigeEvidenciaId" },
                unique: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_EvidenciasInbound_ArchivoSegunConclusion",
                table: "EvidenciasInbound",
                sql: "(\"SoloConclusionAptitud\" AND (\"ArchivoUrl\" IS NULL) = (\"HuellaSha256\" IS NULL) AND (\"ConclusionAptitud\" IS NOT NULL OR (\"Estado\" = 'Rechazada' AND \"ArchivoUrl\" IS NULL AND \"CausaRechazo\" IS NOT NULL AND \"MotivoRechazo\" IS NOT NULL))) OR (NOT \"SoloConclusionAptitud\" AND \"ArchivoUrl\" IS NOT NULL AND \"HuellaSha256\" IS NOT NULL AND \"ConclusionAptitud\" IS NULL)");

            migrationBuilder.AddCheckConstraint(
                name: "CK_EvidenciasInbound_CorreccionDeOtraConclusion",
                table: "EvidenciasInbound",
                sql: "\"CorrigeEvidenciaId\" IS NULL OR (\"SoloConclusionAptitud\" AND \"ConclusionAptitud\" IS NOT NULL AND \"CorrigeEvidenciaId\" <> \"Id\")");

            migrationBuilder.AddForeignKey(
                name: "FK_EvidenciasInbound_CorrigeEvidencia",
                table: "EvidenciasInbound",
                columns: new[] { "TenantId", "CorrigeEvidenciaId" },
                principalTable: "EvidenciasInbound",
                principalColumns: new[] { "TenantId", "Id" },
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.Sql(CrearLecturaDeCupo);
            migrationBuilder.Sql(CorreccionEvidenciasInbound.CrearDisparador);
            migrationBuilder.Sql(CorreccionEvidenciasInbound.CrearFreno);
            migrationBuilder.Sql(CorreccionEvidenciasInbound.CerrarEscritura);
            migrationBuilder.Sql(CorreccionEvidenciasInbound.OcultarConclusionRechazada);
            migrationBuilder.Sql(Reescritura(SinArchivo, ConArchivo));
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(PropietarioFuncionesInbound.Comprobar);

            // Validar antes de tocar las funciones. El bloqueo de ALTER TABLE cubre también la vuelta al índice antiguo.
            migrationBuilder.AddCheckConstraint("CK_Reversion_SinCorrecciones", "EvidenciasInbound", "\"CorrigeEvidenciaId\" IS NULL");
            migrationBuilder.AddCheckConstraint("CK_Reversion_SinDevueltas", "EvidenciasInbound",
                "NOT \"SoloConclusionAptitud\" OR \"ConclusionAptitud\" IS NOT NULL");

            migrationBuilder.Sql(Reescritura(ConArchivo, SinArchivo));
            migrationBuilder.Sql(CorreccionEvidenciasInbound.MostrarConclusionRechazada);
            migrationBuilder.Sql("""
                DROP TRIGGER IF EXISTS "TR_EvidenciasInbound_04" ON public."EvidenciasInbound";
                DROP FUNCTION public.evidencia_inbound_04_cerrada();
                DROP FUNCTION public.app_inbound_tce_asignaciones_confirmadas_para_cupo(uuid, uuid, uuid);
                """);
            migrationBuilder.Sql(CorreccionEvidenciasInbound.QuitarDisparador);

            migrationBuilder.DropForeignKey(
                name: "FK_EvidenciasInbound_CorrigeEvidencia",
                table: "EvidenciasInbound");

            migrationBuilder.DropUniqueConstraint(
                name: "AK_EvidenciasInbound_TenantId_Id",
                table: "EvidenciasInbound");

            migrationBuilder.DropIndex(
                name: "IX_EvidenciasInbound_TenantId_Contrato_DocumentoOrigen",
                table: "EvidenciasInbound");

            migrationBuilder.DropIndex(
                name: "UX_EvidenciasInbound_CorrigeEvidencia",
                table: "EvidenciasInbound");

            migrationBuilder.DropCheckConstraint(
                name: "CK_EvidenciasInbound_ArchivoSegunConclusion",
                table: "EvidenciasInbound");

            migrationBuilder.DropCheckConstraint(
                name: "CK_EvidenciasInbound_CorreccionDeOtraConclusion",
                table: "EvidenciasInbound");

            migrationBuilder.DropColumn(
                name: "CorrigeEvidenciaId",
                table: "EvidenciasInbound");

            migrationBuilder.CreateIndex(
                name: "IX_EvidenciasInbound_TenantId_Contrato_DocumentoOrigen",
                table: "EvidenciasInbound",
                columns: new[] { "TenantId", "ContratoAccesoId", "DocumentoOrigenId", "EsRevalidacionPorCorte" },
                unique: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_EvidenciasInbound_ArchivoSegunConclusion",
                table: "EvidenciasInbound",
                sql: "(\"SoloConclusionAptitud\" AND (\"ArchivoUrl\" IS NULL) = (\"HuellaSha256\" IS NULL) AND \"ConclusionAptitud\" IS NOT NULL) OR (NOT \"SoloConclusionAptitud\" AND \"ArchivoUrl\" IS NOT NULL AND \"HuellaSha256\" IS NOT NULL AND \"ConclusionAptitud\" IS NULL)");

            // La de correcciones ha caído con su columna.
            migrationBuilder.DropCheckConstraint("CK_Reversion_SinDevueltas", "EvidenciasInbound");
        }
    }
}
