using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>
    /// La lectura de asignaciones del Tenant TCE exige el testigo de la v2. Mis ingresos admite hasta 92 días
    /// inclusivos y el atajo de vinculación exige una referencia sin estado final.
    /// </summary>
    public partial class AcotaLecturasYReferenciaInbound : Migration
    {
        private const string AsignacionesV1 = "public.app_inbound_tce_asignaciones_del_contrato(uuid)";

        // PorContrato conserva el cuerpo original como CREATE OR REPLACE, sin repetir sus privilegios.
        private static string ReferenciaAnterior => LecturaInboundPorParticipacion.PorContrato(
            AnadeVinculoContratoPorCifInbound.CreaPredicadoTenantTecElegibleParaContrato).ReplaceLineEndings("\n");

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql($"REVOKE EXECUTE ON FUNCTION {AsignacionesV1} FROM cae_app_runtime;");

            // ObtenerIngresosTecQuery cuenta ambos extremos. Se descartan las fechas infinitas antes de restar.
            migrationBuilder.Sql(UnaSolaVez(EndureceFuncionesDefinerInbound.IngresosEndurecida,
                "OR p_hasta < p_desde THEN",
                """
                OR p_hasta < p_desde
                       OR NOT pg_catalog.isfinite(p_desde) OR NOT pg_catalog.isfinite(p_hasta) THEN
                        RETURN;
                    END IF;
                    IF p_hasta - p_desde >= 92 THEN
                """));

            // ContratoVinculadoSinFinalizar.SinEstadoFinal también contempla el cierre real sin cambio de estado.
            migrationBuilder.Sql(UnaSolaVez(ReferenciaAnterior,
                """AND NOT c."EstaEliminado";""",
                """
                AND NOT c."EstaEliminado"
                       AND (c."Estado" = 'PendienteDeConfirmar'
                            OR (c."Estado" IN ('Activo', 'Suspendido') AND c."FechaCierreReal" IS NULL));
                """));
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(ReferenciaAnterior);
            migrationBuilder.Sql(EndureceFuncionesDefinerInbound.IngresosEndurecida);
            migrationBuilder.Sql($"GRANT EXECUTE ON FUNCTION {AsignacionesV1} TO cae_app_runtime;");
        }

        private static string UnaSolaVez(string texto, string anterior, string nuevo)
        {
            var inicio = texto.IndexOf(anterior, StringComparison.Ordinal);
            if (inicio < 0 || inicio != texto.LastIndexOf(anterior, StringComparison.Ordinal))
                throw new InvalidOperationException($"Se esperaba una sola aparición de «{anterior}».");
            return texto.Remove(inicio, anterior.Length).Insert(inicio, nuevo.ReplaceLineEndings("\n"));
        }
    }
}
