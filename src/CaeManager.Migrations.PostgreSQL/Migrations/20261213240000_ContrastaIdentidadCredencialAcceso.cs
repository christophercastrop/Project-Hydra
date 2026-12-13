using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    public partial class ContrastaIdentidadCredencialAcceso : Migration
    {
        // Definición exacta de ExcluyeCentrosDeBajaDelCarneTec, incluidos los filtros de participación y asignación.
        private const string UnionCentro =
            """
            JOIN public."Centros" ce ON ce."TenantId" = c."TenantId" AND ce."Id" = c."CentroId"
            """;

        private static string Anterior => Sustituir(AlineaCierreRealLecturasInboundConAptitud.CredencialesAlineada,
            UnionCentro, UnionCentro + " AND NOT ce.\"EstaEliminado\"");

        // ValidadorIdentificacion.Normalizar: separadores, mayúsculas y cero inicial del DNI de siete cifras.
        // El documento ausente nunca acredita una coincidencia. Ninguno de los dos números sale de la función.
        private static string Normalizado(string columna) =>
            $$"""
            pg_catalog.regexp_replace(
                NULLIF(pg_catalog.upper(pg_catalog.regexp_replace({{columna}}, '[[:space:].-]', '', 'g')), ''),
                '^([0-9]{7}[A-Z])$', E'0\\1')
            """;

        private static string CoincideDocumento =>
            $$"""
            EXISTS (
                SELECT 1 FROM public."Trabajadores" t
                 WHERE t."TenantId" = v_tec AND t."Id" = cr."TrabajadorOrigenId"
                   AND NOT t."EstaEliminado" AND t."AnonimizadoEnUtc" IS NULL
                   AND {{Normalizado("t.\"Dni\"")}} = {{Normalizado("cr.\"SujetoDocumentoIdentidad\"")}}
            )
            """;

        // El cotejo individual en un Centro se usa en portería, también por la versión anterior.
        // Las consultas de cartera y de emisión o regeneración no pasan ambos filtros. Conservan todas las asignaciones.
        private const string FiltroTrabajador = "AND (p_trabajador IS NULL OR a.id = p_trabajador)";
        private static string CotejoIndividual =>
            $$"""
            {{FiltroTrabajador}}
                       AND (p_centro IS NULL OR p_trabajador IS NULL OR NOT EXISTS (
                           SELECT 1 FROM public."CredencialesAcceso" cr
                            WHERE cr."TenantId" = v_tce AND cr."TenantOrigenId" = v_tec
                              AND cr."TrabajadorOrigenId" = p_trabajador
                              AND cr."Estado" = 'Emitida' AND NOT cr."EstaEliminado"
                              AND NOT {{CoincideDocumento}}))
            """;

        protected override void Up(MigrationBuilder migrationBuilder)
        {
            var conDocumento = Sustituir(Anterior, "(cr.\"Estado\" = 'Emitida') AS disponible",
                $"(cr.\"Estado\" = 'Emitida' AND {CoincideDocumento}) AS disponible");
            migrationBuilder.Sql(Sustituir(conDocumento, "AND NOT e.\"EstaEliminado\")",
                "AND e.\"Estado\" = 'Aceptada' AND NOT e.\"EstaEliminado\")"));
            migrationBuilder.Sql(Sustituir(AlineaCierreRealLecturasInboundConAptitud.AsignacionesTceAlineada,
                FiltroTrabajador, CotejoIndividual));
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(AlineaCierreRealLecturasInboundConAptitud.AsignacionesTceAlineada);
            migrationBuilder.Sql(Anterior);
        }

        private static string Sustituir(string sql, string anterior, string nuevo)
        {
            var inicio = sql.IndexOf(anterior, StringComparison.Ordinal);
            if (inicio < 0 || inicio != sql.LastIndexOf(anterior, StringComparison.Ordinal))
                throw new InvalidOperationException("Se esperaba una única coincidencia en la lectura de credenciales: " + anterior);
            return sql.Replace(anterior, nuevo.ReplaceLineEndings("\n"), StringComparison.Ordinal);
        }
    }
}
