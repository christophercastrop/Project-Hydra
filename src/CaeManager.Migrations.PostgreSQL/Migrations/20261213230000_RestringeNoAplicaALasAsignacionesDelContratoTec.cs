using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using static CaeManager.Migrations.PostgreSQL.Migrations.LecturaInboundPorParticipacion;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations;

/// <summary>
/// C-1. La versión de reversión ya filtra las asignaciones en la misma instantánea que los requerimientos.
/// Solo se acotan los ids del «No aplica» individual. CREATE OR REPLACE conserva propietario y permisos.
/// </summary>
public partial class RestringeNoAplicaALasAsignacionesDelContratoTec : Migration
{
    private static string RequerimientosAnteriores
    {
        get
        {
            // El bloque de reingreso cambia la firma. Extraemos solo la función, sin el DROP ni el cambio de propietario.
            const string inicio = "CREATE FUNCTION public.app_inbound_tec_requerimientos()";
            var bloque = new AnadeTratamientoRequisitosReingresoInbound().UpOperations
                .OfType<SqlOperation>().Single(o => o.Sql.Contains(inicio, StringComparison.Ordinal))
                .Sql.ReplaceLineEndings("\n");
            return PorContrato(bloque[bloque.IndexOf(inicio, StringComparison.Ordinal)..]);
        }
    }

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        const string trabajador = "AND t.\"AnonimizadoEnUtc\" IS NULL";
        migrationBuilder.Sql(UnaSolaVez(RequerimientosAnteriores, trabajador, trabajador + """

                                AND EXISTS (
                                    SELECT 1 FROM public."AsignacionesTrabajadorContratoAcceso" a
                                     WHERE a."TenantId" = v_tec AND a."TrabajadorId" = t."Id"
                                       AND a."TenantTceId" = c."TenantId" AND a."ContratoAccesoId" = c."Id"
                                       AND a."CentroId" = c."CentroId" AND a."RetiradaEnUtc" IS NULL
                                       AND a."Estado" IN ('PendienteDeConfirmar', 'Confirmada'))
            """.ReplaceLineEndings("\n")));
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(RequerimientosAnteriores);
    }
}
