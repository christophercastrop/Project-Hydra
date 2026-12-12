using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>
    /// A-6 y C-1 (2026-12-12). Solo cambia la confirmación nueva y la lista de sujetos del «No aplica».
    /// CREATE OR REPLACE conserva las firmas, el propietario y los privilegios de ambas funciones.
    /// </summary>
    public partial class AcotaDecisionesYRequerimientosInbound : Migration
    {
        private const string AntesDelCupo = "IF p_confirmar AND v_cupo IS NOT NULL THEN";
        private const string ExcepcionDelContrato = "AND e.\"RequisitoId\" = r.\"Id\" AND NOT e.\"EstaEliminado\"";

        // El contrato y la asignación ya están bloqueados. La Participación Activa queda protegida frente
        // a una retirada hasta el COMMIT. Rechazar y repetir una decisión no pasan por esta comprobación.
        // A-6 ampliada (2026-12-12): lista de estados admitidos, la misma que la función de asignar del Tenant TEC
        // (por confirmar, Activo y Suspendido sin cierre real). Cancelado, Finalizado y Rechazado quedan fuera, y
        // cualquier estado que se añada después también. FechaCierreReal cubre el Suspendido finalizado, cuya columna
        // sigue en Suspendido.
        private const string Confirmacion =
            """
            IF p_confirmar THEN
                    PERFORM 1
                      FROM public."ContratosAcceso" c
                      JOIN public."ParticipacionesContratoAcceso" pa
                        ON pa."TenantId" = c."TenantId" AND pa."ContratoAccesoId" = c."Id"
                     WHERE c."TenantId" = v_tce AND c."Id" = p_contrato
                       AND c."Estado" IN ('PendienteDeConfirmar', 'Activo', 'Suspendido') AND c."FechaCierreReal" IS NULL
                       AND pa."TenantContratistaId" = v_tec AND NOT pa."EstaEliminado" AND pa."Estado" = 'Activa'
                       FOR SHARE OF pa;
                    IF NOT FOUND OR EXISTS (
                        SELECT 1 FROM public."ConfirmacionesTenantTce" cf
                         WHERE cf."TenantId" = v_tec AND cf."TenantTceId" = v_tce
                           AND cf."Estado" = 'Rechazado' AND cf."SustituidaEnUtc" IS NULL
                    ) THEN
                        RETURN 'NoEncontrada';
                    END IF;
                END IF;
            """;

        private const string AsignacionDelSujeto =
            """
            AND EXISTS (SELECT 1 FROM public."AsignacionesTrabajadorContratoAcceso" a
                                               WHERE a."TenantId" = v_tec AND a."TenantTceId" = c."TenantId"
                                                 AND a."ContratoAccesoId" = c."Id" AND a."CentroId" = c."CentroId"
                                                 AND a."TrabajadorId" = e."SujetoId" AND a."RetiradaEnUtc" IS NULL
                                                 AND a."Estado" IN ('PendienteDeConfirmar', 'Confirmada'))
            """;

        // La migración original recreaba la función. Solo se reutiliza el cuerpo vigente, sin DROP ni privilegios.
        private static string RequerimientosAnteriores => LecturaInboundPorParticipacion.PorContrato(
            UnaSolaVez(AnadeLecturaPerfilesDelContratoInbound.RequerimientosTecSinTrabajadoresRetirados,
                "DROP FUNCTION public.app_inbound_tec_requerimientos();", "").TrimStart());

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(UnaSolaVez(EndureceFuncionesDefinerInbound.DecisionEndurecida, AntesDelCupo,
                Confirmacion.ReplaceLineEndings("\n") + "\n    " + AntesDelCupo));
            migrationBuilder.Sql(UnaSolaVez(RequerimientosAnteriores, ExcepcionDelContrato,
                ExcepcionDelContrato + "\n                                " + AsignacionDelSujeto.ReplaceLineEndings("\n")));
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(RequerimientosAnteriores);
            migrationBuilder.Sql(EndureceFuncionesDefinerInbound.DecisionEndurecida);
        }

        private static string UnaSolaVez(string texto, string anterior, string nuevo)
        {
            var primera = texto.IndexOf(anterior, StringComparison.Ordinal);
            if (primera < 0 || texto.IndexOf(anterior, primera + anterior.Length, StringComparison.Ordinal) >= 0)
                throw new InvalidOperationException($"Se esperaba una sola aparición de «{anterior}».");
            return texto.Remove(primera, anterior.Length).Insert(primera, nuevo);
        }
    }
}
