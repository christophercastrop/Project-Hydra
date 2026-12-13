using System;
using Microsoft.EntityFrameworkCore.Migrations;
using static CaeManager.Migrations.PostgreSQL.Migrations.LecturaInboundPorParticipacion;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>
    /// El Tenant TEC solo puede decidir mientras su Participación siga visible en la lista de contratos vinculados.
    /// Se sigue exigiendo que <c>TenantContratistaId</c> del contrato identifique al mismo Tenant TEC.
    /// El disparador <c>TR_ParticipacionesContratoAcceso_TenantContratista</c> impide que ese identificador
    /// difiera entre el contrato y la Participación de la Empresa contratista.
    /// CREATE OR REPLACE conserva el propietario y los permisos de la función en ambos sentidos.
    /// </summary>
    public partial class ExigeParticipacionVisibleAlDecidirContratoTec : Migration
    {
        private static string DecisionAnterior
        {
            get
            {
                var bloque = ExigeParNoRechazadoYContratoAbiertoInbound.DecidirContrato;
                var fin = bloque.IndexOf("REVOKE ALL ON FUNCTION ", StringComparison.Ordinal);
                if (fin < 0 || !bloque[..fin].TrimEnd().EndsWith("$$;", StringComparison.Ordinal))
                    throw new InvalidOperationException("No se pudo aislar la función de decisión del Tenant TEC.");
                return bloque[..fin].TrimEnd();
            }
        }

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            var decision = UnaSolaVez(DecisionAnterior, "v_tec uuid;",
                "v_tec uuid;\n    v_hoy date := (pg_catalog.now() AT TIME ZONE 'Europe/Madrid')::date;");

            // Solo se bloquea un contrato que ya cumple todas las condiciones de la decisión, incluidas
            // la línea Inbound del Tenant TCE y la regla del par rechazado.
            var inicio = decision.IndexOf("WHERE c.\"Id\" = p_contrato", StringComparison.Ordinal);
            var fin = decision.IndexOf("RETURNING c.\"Estado\"", StringComparison.Ordinal);
            if (inicio < 0 || fin <= inicio)
                throw new InvalidOperationException("No se pudieron aislar las condiciones de decisión del contrato.");
            var condiciones = decision[inicio..fin].TrimEnd();

            // El runtime del Tenant TCE también puede anular o retirar solo la fila de Participación.
            // FOR SHARE reevalúa la fila si hubo que esperar y la protege hasta el final de la transacción.
            var visibleBloqueada = UnaSolaVez(ParticipacionVisibleDelTenantTec,
                "pa.\"FechaRetirada\")))", "pa.\"FechaRetirada\")) FOR SHARE OF pa)");
            decision = UnaSolaVez(decision, FiltroPorContrato, $"{FiltroPorContrato}\n       AND {visibleBloqueada}");

            // El UPDATE evalúa su WHERE antes de bloquear el contrato. Tomamos primero el contrato,
            // como al cambiar las Participaciones del agregado, y después la Participación en el UPDATE.
            const string actualizar = "UPDATE public.\"ContratosAcceso\" c";
            migrationBuilder.Sql(UnaSolaVez(decision, actualizar, $$"""
                PERFORM 1 FROM public."ContratosAcceso" c
                 {{condiciones}}
                   AND {{ParticipacionVisibleDelTenantTec}}
                   FOR NO KEY UPDATE OF c;
                IF NOT FOUND THEN
                    RETURN NULL;
                END IF;
                {{actualizar}}
            """));
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(DecisionAnterior);
        }
    }
}
