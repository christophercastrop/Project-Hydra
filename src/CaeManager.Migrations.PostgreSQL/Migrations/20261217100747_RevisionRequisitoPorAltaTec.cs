using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using static CaeManager.Migrations.PostgreSQL.Migrations.LecturaInboundPorParticipacion;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <inheritdoc />
    public partial class RevisionRequisitoPorAltaTec : Migration
    {
        // La misma selección que HistorialRequisito.ParaContrato. La revisión contiene los valores
        // previos al cambio. La primera que dejó fuera al contrato después del último cambio general
        // es la que le corresponde. Se conservan las comprobaciones y la traza de la función anterior.
        private static string Anterior => new RestringeNoAplicaALasAsignacionesDelContratoTec().UpOperations
            .OfType<SqlOperation>().Single().Sql.ReplaceLineEndings("\n");

        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Las FK de ajustes y excepciones propagan los cambios de nivel. Un cambio limitado a
            // futuras altas no puede modificar el nivel del que dependen contratos anteriores.
            migrationBuilder.Sql("""
                ALTER TABLE public."RequisitosPlantilla" ADD CONSTRAINT "CK_RequisitosPlantilla_NivelVersionado"
                    CHECK ("HistorialEdiciones" = '[]'::jsonb
                        OR ("HistorialEdiciones" -> 0 ->> 'NivelOrigen') IS NOT DISTINCT FROM "NivelOrigen"::text);
                """);
            const string join = "JOIN public.\"RequisitosPlantilla\" r";
            const string filtro = "ON r.\"TenantId\" = p.\"TenantId\" AND r.\"PlantillaId\" = p.\"Id\" AND r.\"Activo\"";
            var sql = UnaSolaVez(Anterior, join, "JOIN public.\"RequisitosPlantilla\" vigente");
            migrationBuilder.Sql(UnaSolaVez(sql, filtro, """
                ON vigente."TenantId" = p."TenantId" AND vigente."PlantillaId" = p."Id" AND vigente."Activo"
                CROSS JOIN LATERAL pg_catalog.jsonb_populate_record(vigente, COALESCE((
                    SELECT ed.foto
                      FROM (
                          SELECT x.foto, x.posicion, pg_catalog.max(x.posicion)
                              FILTER (WHERE (x.foto ->> 'TambienExistentes')::boolean) OVER () AS ultima_general
                            FROM pg_catalog.jsonb_array_elements(vigente."HistorialEdiciones") WITH ORDINALITY AS x(foto, posicion)
                      ) ed
                     WHERE ed.posicion > COALESCE(ed.ultima_general, 0)
                       AND (ed.foto ->> 'HastaAltaInclusive')::bigint >= c."OrdenAltaRequisitos"
                     ORDER BY ed.posicion LIMIT 1
                ), '{}'::jsonb)) r
                """.ReplaceLineEndings("\n")));
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $aislamiento$
                BEGIN
                    IF current_setting('transaction_isolation') <> 'read committed' THEN
                        RAISE EXCEPTION 'La reversión requiere READ COMMITTED.' USING ERRCODE = '25000';
                    END IF;
                END;
                $aislamiento$;
                LOCK TABLE public."RequisitosPlantilla" IN ACCESS EXCLUSIVE MODE;
                ALTER TABLE ONLY public."RequisitosPlantilla" NO FORCE ROW LEVEL SECURITY;
                DO $control$
                BEGIN
                    IF pg_catalog.row_security_active('public."RequisitosPlantilla"'::regclass)
                       OR EXISTS (SELECT 1 FROM public."RequisitosPlantilla" WHERE "HistorialEdiciones" <> '[]'::jsonb) THEN
                        RAISE EXCEPTION 'El Tenant TEC necesita la lectura por revisión.' USING ERRCODE = '23514';
                    END IF;
                END;
                $control$;
                ALTER TABLE ONLY public."RequisitosPlantilla" FORCE ROW LEVEL SECURITY;
                ALTER TABLE public."RequisitosPlantilla" DROP CONSTRAINT "CK_RequisitosPlantilla_NivelVersionado";
                """);
            migrationBuilder.Sql(Anterior);
        }
    }
}
