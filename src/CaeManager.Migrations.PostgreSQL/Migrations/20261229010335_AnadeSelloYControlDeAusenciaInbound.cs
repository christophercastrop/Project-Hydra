using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <inheritdoc />
    public partial class AnadeSelloYControlDeAusenciaInbound : Migration
    {
        // Lista cerrada para que ninguna columna futura quede visible a Soporte TALVEG por accidente.
        private const string LecturaSoporte = """
            ("Id", "TenantId", "ContratoAccesoId", "TenantOrigenId", "DocumentoOrigenId", "HuellaOriginalSha256",
             "TipoDocumentoId", "Tipo", "Via", "CausaRechazo", "MotivoRechazo", "FechaEmisionVista", "FechaVencimientoVista",
             "RegistradoPorUsuarioId", "RegistradoEnUtc", "EfectivoDesdeUtc", "Estado", "DeshechoEnUtc", "MaterializadoEnUtc",
             "DescartadoEnUtc", "EvidenciaId", "OriginalFaltaDesdeUtc")
            """;

        private static readonly string Permisos = $"""
            REVOKE SELECT ON TABLE public."VeredictosInbound" FROM cae_app_soporte;
            GRANT SELECT {LecturaSoporte} ON TABLE public."VeredictosInbound" TO cae_app_soporte;
            GRANT UPDATE ("OriginalFaltaDesdeUtc") ON TABLE public."VeredictosInbound" TO cae_app_runtime;
            """;

        private static readonly string PermisosAnteriores = $"""
            REVOKE UPDATE ("OriginalFaltaDesdeUtc") ON TABLE public."VeredictosInbound" FROM cae_app_runtime;
            REVOKE SELECT {LecturaSoporte} ON TABLE public."VeredictosInbound" FROM cae_app_soporte;
            GRANT SELECT ON TABLE public."VeredictosInbound" TO cae_app_soporte;
            """;

        private static string ConProteccionDelSello()
        {
            var funcion = ConcedeEscrituraVeredictosInbound.FuncionConEvidenciaCoherente;
            InsertarAntes("        IF NEW.\"Estado\" IS DISTINCT FROM 'EnVentana' THEN", """
                        IF NEW."OriginalFaltaDesdeUtc" IS NOT NULL THEN
                            RAISE EXCEPTION 'El veredicto nace sin marca de ausencia.'
                                USING ERRCODE = '23514', CONSTRAINT = 'TR_VeredictosInbound_NaceSinAusencia';
                        END IF;
                """);
            InsertarAntes("       OR NEW.\"RegistradoEnUtc\" IS DISTINCT FROM OLD.\"RegistradoEnUtc\"", """
                       OR NEW."SelloAutorSha256" IS DISTINCT FROM OLD."SelloAutorSha256"
                """);
            // La guarda de terminales ya ha exigido OLD.Estado = EnVentana. La propuesta provisional
            // usa AddYears(1000) en UTC, también el 29 de febrero. Un cambio a nulo exige igualmente el fin de ventana.
            InsertarAntes("    IF NEW.\"Estado\" = 'Deshecho' THEN", """
                    IF NEW."OriginalFaltaDesdeUtc" IS DISTINCT FROM OLD."OriginalFaltaDesdeUtc" THEN
                        DECLARE
                            ahora timestamptz := pg_catalog.clock_timestamp();
                            provisional timestamptz := ((ahora AT TIME ZONE 'UTC') + interval '1000 years') AT TIME ZONE 'UTC';
                        BEGIN
                            IF ahora <= OLD."EfectivoDesdeUtc" OR
                               (NEW."OriginalFaltaDesdeUtc" IS NOT NULL
                                AND NEW."OriginalFaltaDesdeUtc" NOT BETWEEN ahora - interval '5 seconds' AND ahora + interval '5 seconds'
                                AND NEW."OriginalFaltaDesdeUtc" NOT BETWEEN provisional - interval '5 seconds' AND provisional + interval '5 seconds') THEN
                                RAISE EXCEPTION 'La marca de ausencia requiere el fin de la ventana y una hora válida.'
                                    USING ERRCODE = '23514', CONSTRAINT = 'TR_VeredictosInbound_Ausencia';
                            END IF;
                        END;
                    END IF;
                """);
            return funcion;

            void InsertarAntes(string ancla, string bloque)
            {
                var indice = funcion.IndexOf(ancla, StringComparison.Ordinal);
                if (indice < 0 || indice != funcion.LastIndexOf(ancla, StringComparison.Ordinal))
                    throw new InvalidOperationException("No se reconoce la función del veredicto en " + ancla);
                funcion = funcion.Insert(indice, bloque.ReplaceLineEndings("\n") + "\n");
            }
        }

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(PropietarioFuncionesInbound.Comprobar);

            migrationBuilder.AddColumn<DateTime>(
                name: "OriginalFaltaDesdeUtc",
                table: "VeredictosInbound",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SelloAutorSha256",
                table: "VeredictosInbound",
                type: "character(64)",
                fixedLength: true,
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_VeredictosInbound_SelloAutor",
                table: "VeredictosInbound",
                sql: "\"SelloAutorSha256\" IS NULL OR \"SelloAutorSha256\" ~ '^[0-9a-f]{64}$'");

            migrationBuilder.Sql(ResguardoInbound.Recuperar("resguardo_inbound_07", "VeredictosInbound",
                """
                t."RegistradoEnUtc" = r."RegistradoEnUtc" AND t."RegistradoPorUsuarioId" = r."RegistradoPorUsuarioId"
                AND t."DocumentoOrigenId" = r."DocumentoOrigenId"
                """, "SelloAutorSha256", "OriginalFaltaDesdeUtc", SoloRecuperacion));
            migrationBuilder.Sql(ConProteccionDelSello());
            migrationBuilder.Sql(Permisos);
            migrationBuilder.Sql(CentroEliminadoParaTecInbound.Crea);
        }

        // El disparador anterior rechaza cualquier UPDATE de una decisión terminal. Bajo el
        // bloqueo del ADD COLUMN solo se permite reponer los dos valores exactos del resguardo.
        // El cuerpo definitivo se instala en la misma transacción, antes de soltar el bloqueo.
        private const string SoloRecuperacion = """
            CREATE OR REPLACE FUNCTION public.veredicto_inbound_solo_avanza() RETURNS trigger
                LANGUAGE plpgsql SET search_path TO 'pg_catalog', 'pg_temp' AS $reponer$
            BEGIN
                IF TG_OP <> 'UPDATE'
                   OR OLD."SelloAutorSha256" IS NOT NULL OR OLD."OriginalFaltaDesdeUtc" IS NOT NULL
                   OR to_jsonb(OLD) - 'SelloAutorSha256' - 'OriginalFaltaDesdeUtc'
                      IS DISTINCT FROM to_jsonb(NEW) - 'SelloAutorSha256' - 'OriginalFaltaDesdeUtc'
                   OR NOT EXISTS (SELECT FROM resguardo_inbound_07.copia r
                       WHERE r."TenantId" = OLD."TenantId" AND r."Id" = OLD."Id"
                         AND r."SelloAutorSha256" IS NOT DISTINCT FROM NEW."SelloAutorSha256"
                         AND r."OriginalFaltaDesdeUtc" IS NOT DISTINCT FROM NEW."OriginalFaltaDesdeUtc") THEN
                    RAISE EXCEPTION 'Solo se pueden recuperar los valores originales del veredicto.' USING ERRCODE = '23514';
                END IF;
                RETURN NEW;
            END
            $reponer$;
            """;

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(ResguardoInbound.Guardar("resguardo_inbound_07", "VeredictosInbound",
                """
                "RegistradoEnUtc", "RegistradoPorUsuarioId", "DocumentoOrigenId", "SelloAutorSha256", "OriginalFaltaDesdeUtc"
                """, "\"SelloAutorSha256\" IS NOT NULL OR \"OriginalFaltaDesdeUtc\" IS NOT NULL"));

            migrationBuilder.Sql(CentroEliminadoParaTecInbound.Quita);
            migrationBuilder.Sql(PermisosAnteriores);
            migrationBuilder.Sql(ConcedeEscrituraVeredictosInbound.FuncionConEvidenciaCoherente);

            migrationBuilder.DropCheckConstraint(
                name: "CK_VeredictosInbound_SelloAutor",
                table: "VeredictosInbound");

            migrationBuilder.DropColumn(
                name: "OriginalFaltaDesdeUtc",
                table: "VeredictosInbound");

            migrationBuilder.DropColumn(
                name: "SelloAutorSha256",
                table: "VeredictosInbound");
        }
    }
}
