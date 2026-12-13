using System;
using Microsoft.EntityFrameworkCore.Migrations;
using static CaeManager.Migrations.PostgreSQL.Migrations.LecturaInboundPorParticipacion;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>
    /// La lista del Tenant TEC admite Participaciones futuras. En los requerimientos, archivar cualquiera de los
    /// dos tipos descarta la equivalencia y conserva el requisito. CREATE OR REPLACE conserva propietario y permisos.
    /// </summary>
    public partial class ContratosPorParticipacionYEquivalenciasSinTiposArchivadosTec : Migration
    {
        // El bloque original crea también la función de decisión. Solo se reescribe la primera función.
        private static string ContratosAnteriores
        {
            get
            {
                var bloque = AnadeAsignacionYCorteLecturaInbound.FuncionesTec;
                var fin = bloque.IndexOf("CREATE FUNCTION public.app_inbound_tec_decidir_contrato(", StringComparison.Ordinal);
                if (fin < 0 || !bloque.StartsWith("CREATE FUNCTION public.app_inbound_tec_contratos_vinculados()", StringComparison.Ordinal))
                    throw new InvalidOperationException("No se pudo aislar la lectura de contratos vinculados del Tenant TEC.");
                return PorContrato(bloque[..fin]);
            }
        }

        // La última redefinición incluye DROP y permisos. Aquí la firma se conserva en ambos sentidos.
        private static string RequerimientosAnteriores
        {
            get
            {
                var bloque = AnadeLecturaPerfilesDelContratoInbound.RequerimientosTecSinTrabajadoresRetirados;
                const string baja = "DROP FUNCTION public.app_inbound_tec_requerimientos();";
                if (!bloque.StartsWith(baja, StringComparison.Ordinal))
                    throw new InvalidOperationException("Se esperaba la redefinición de los requerimientos del Tenant TEC.");
                return PorContrato(bloque[baja.Length..].TrimStart());
            }
        }

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            var contratos = UnaSolaVez(ContratosAnteriores, FiltroPorContrato, ParticipacionVisibleDelTenantTec);
            migrationBuilder.Sql(UnaSolaVez(contratos, "v_tec uuid;",
                "v_tec uuid;\n    v_hoy date := (pg_catalog.now() AT TIME ZONE 'Europe/Madrid')::date;"));

            const string equivalencia = "eq.\"TipoDocumentoId\" <> r.\"TipoDocumentoId\"";
            migrationBuilder.Sql(UnaSolaVez(RequerimientosAnteriores, equivalencia,
                equivalencia + " AND NOT tq.\"Archivado\" AND NOT td.\"Archivado\""));
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(RequerimientosAnteriores);
            migrationBuilder.Sql(ContratosAnteriores);
        }
    }
}
