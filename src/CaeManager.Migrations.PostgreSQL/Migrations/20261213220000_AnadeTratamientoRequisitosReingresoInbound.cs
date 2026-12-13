using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using static CaeManager.Migrations.PostgreSQL.Migrations.LecturaInboundPorParticipacion;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations;

public partial class AnadeTratamientoRequisitosReingresoInbound : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "TratamientoReingreso", table: "ParticipacionesContratoAcceso",
            type: "character varying(20)", maxLength: 20, nullable: true);
        migrationBuilder.AddColumn<DateTime>(
            name: "ReingresoEnUtc", table: "ParticipacionesContratoAcceso",
            type: "timestamp with time zone", nullable: true);
        migrationBuilder.AddColumn<Guid>(
            name: "ReingresoPorUsuarioId", table: "ParticipacionesContratoAcceso",
            type: "uuid", nullable: true);
        migrationBuilder.AddColumn<DateTime>(
            name: "CorteRequisitosEnUtc", table: "ParticipacionesContratoAcceso",
            type: "timestamp with time zone", nullable: true);
        migrationBuilder.AddColumn<string>(
            name: "TratamientoCorte", table: "ParticipacionesContratoAcceso",
            type: "character varying(20)", maxLength: 20, nullable: true);
        migrationBuilder.AddCheckConstraint(
            name: "CK_ParticipacionesContratoAcceso_ReingresoCoherente", table: "ParticipacionesContratoAcceso",
            sql: """("TratamientoReingreso" IS NULL) = ("ReingresoPorUsuarioId" IS NULL) AND ("TratamientoReingreso" IS NULL) = ("ReingresoEnUtc" IS NULL)""");
        migrationBuilder.AddCheckConstraint(
            name: "CK_ParticipacionesContratoAcceso_CorteCoherente", table: "ParticipacionesContratoAcceso",
            sql: """
            (("TratamientoCorte" IS NULL AND "CorteRequisitosEnUtc" IS NULL
              AND ("TratamientoReingreso" IS NULL OR "TratamientoReingreso" = 'Conservar'))
             OR ("TratamientoCorte" IN ('Rechazar', 'Limpiar') AND "CorteRequisitosEnUtc" IS NOT NULL
                 AND ("TratamientoReingreso" = 'Conservar'
                      OR ("TratamientoReingreso" = "TratamientoCorte" AND "ReingresoEnUtc" = "CorteRequisitosEnUtc")))) IS TRUE
            """.ReplaceLineEndings("\n"));
        migrationBuilder.AddColumn<DateTime>(
            name: "SubidoEnUtc", table: "EvidenciasInbound",
            type: "timestamp with time zone", nullable: true);

        migrationBuilder.Sql(Requerimientos(conReingreso: true));

        // La fecha de validación puede cambiar. Un documento anterior, incluso si se validó después
        // de salir de la cola, no acredita. La función sigue ocultando toda conclusión de salud aceptada.
        const string tenantTec = """pa."TenantContratistaId" = v_tec""";
        migrationBuilder.Sql(UnaSolaVez(VeredictosAnteriores, tenantTec, tenantTec + """

                                      AND (pa."CorteRequisitosEnUtc" IS NULL OR e."SubidoEnUtc" > pa."CorteRequisitosEnUtc")
            """));
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(VeredictosAnteriores);
        migrationBuilder.Sql(Requerimientos(conReingreso: false));
        migrationBuilder.DropColumn(name: "SubidoEnUtc", table: "EvidenciasInbound");
        migrationBuilder.DropCheckConstraint(
            name: "CK_ParticipacionesContratoAcceso_ReingresoCoherente", table: "ParticipacionesContratoAcceso");
        migrationBuilder.DropCheckConstraint(
            name: "CK_ParticipacionesContratoAcceso_CorteCoherente", table: "ParticipacionesContratoAcceso");
        migrationBuilder.DropColumn(name: "TratamientoCorte", table: "ParticipacionesContratoAcceso");
        migrationBuilder.DropColumn(name: "CorteRequisitosEnUtc", table: "ParticipacionesContratoAcceso");
        migrationBuilder.DropColumn(name: "ReingresoPorUsuarioId", table: "ParticipacionesContratoAcceso");
        migrationBuilder.DropColumn(name: "ReingresoEnUtc", table: "ParticipacionesContratoAcceso");
        migrationBuilder.DropColumn(name: "TratamientoReingreso", table: "ParticipacionesContratoAcceso");
    }

    // Misma firma de veredictos en ambos sentidos. CREATE OR REPLACE conserva propietario y permisos.
    private static string VeredictosAnteriores => PorContrato(UnaSolaVez(
        LecturaVeredictosTecPorAsignacion.CreaFuncionVeredictosTec,
        "DROP FUNCTION public.app_inbound_tec_veredictos();\n", ""));

    private static string Requerimientos(bool conReingreso)
    {
        const string funcion = "public.app_inbound_tec_requerimientos()";
        var sql = new ContratosPorParticipacionYEquivalenciasSinTiposArchivadosTec().UpOperations
            .OfType<SqlOperation>().Single(o => o.Sql.StartsWith($"CREATE OR REPLACE FUNCTION {funcion}", StringComparison.Ordinal))
            .Sql.ReplaceLineEndings("\n");
        sql = UnaSolaVez(sql, "CREATE OR REPLACE FUNCTION ", "CREATE FUNCTION ");
        if (conReingreso)
        {
            // Proyectamos la misma Participación vigente que exige la consulta. La subconsulta escalar
            // impide elegir una si hay varias. El autor del reingreso no sale del Tenant propietario.
            var participacion = UnaSolaVez(ParticipacionVigenteDelTenantTec.ReplaceLineEndings("\n"),
                "EXISTS (SELECT 1", "(SELECT pa");
            sql = UnaSolaVez(sql, "SELECT c.*", $"SELECT c.*, {participacion} AS participacion");
            const string ultima = "\"TiposEquivalentesNombres\" text[]";
            sql = UnaSolaVez(sql, ultima, ultima + ", \"TratamientoReingreso\" text, \"ReingresoEnUtc\" timestamptz");
            // La Empresa contratista recibe el tratamiento y el instante efectivos, sin datos de auditoría.
            const string columnas = ", COALESCE((c.participacion).\"TratamientoCorte\", (c.participacion).\"TratamientoReingreso\")::text"
                + ", COALESCE((c.participacion).\"CorteRequisitosEnUtc\", (c.participacion).\"ReingresoEnUtc\")";
            sql = UnaSolaVez(sql, "'{}'::text[])", "'{}'::text[])" + columnas);
            sql = UnaSolaVez(sql, "'{}'::uuid[], '{}'::text[]", "'{}'::uuid[], '{}'::text[]" + columnas);
        }

        // Cambia el tipo de retorno. Las columnas nuevas van al final para la versión anterior.
        return $$"""
            DO $migracion$
            DECLARE
                v_propietario name;
            BEGIN
                SELECT pg_catalog.pg_get_userbyid(p.proowner) INTO STRICT v_propietario
                  FROM pg_catalog.pg_proc p WHERE p.oid = '{{funcion}}'::regprocedure;
                DROP FUNCTION {{funcion}};
                {{sql}}
                REVOKE ALL ON FUNCTION {{funcion}} FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;
                GRANT EXECUTE ON FUNCTION {{funcion}} TO cae_app_runtime;
                EXECUTE pg_catalog.format('ALTER FUNCTION {{funcion}} OWNER TO %I', v_propietario);
            END;
            $migracion$;
            """.ReplaceLineEndings("\n");
    }
}
