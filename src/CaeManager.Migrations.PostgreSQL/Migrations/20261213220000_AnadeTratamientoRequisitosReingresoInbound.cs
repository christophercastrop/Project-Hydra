using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using static CaeManager.Migrations.PostgreSQL.Migrations.LecturaInboundPorParticipacion;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations;

public partial class AnadeTratamientoRequisitosReingresoInbound : Migration
{
    private const string IndiceOriginal = "IX_EvidenciasInbound_TenantId_Contrato_DocumentoOrigen";

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // Despliegue: durante el relevo solo la versión nueva debe reincorporar Empresas contratistas.
        // La anterior puede omitir la elección y perder un corte heredado.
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

        migrationBuilder.AddColumn<bool>(
            name: "EsRevalidacionPorCorte", table: "EvidenciasInbound", type: "boolean", nullable: false, defaultValue: false);
        migrationBuilder.DropIndex(IndiceOriginal, "EvidenciasInbound");
        migrationBuilder.CreateIndex(IndiceOriginal, "EvidenciasInbound",
            new[] { "TenantId", "ContratoAccesoId", "DocumentoOrigenId", "EsRevalidacionPorCorte" }, unique: true);

        // El segundo registro exige el primero sin fecha y el corte vigente del mismo Tenant de origen.
        // Se ejecuta con la identidad y la RLS de quien inserta. El original se comprueba bajo bloqueo en el comando.
        migrationBuilder.Sql("""
            CREATE FUNCTION public.evidencia_inbound_revalidacion_por_corte() RETURNS trigger
            LANGUAGE plpgsql SECURITY INVOKER SET search_path = pg_catalog, pg_temp AS $$
            DECLARE
                hoy date := (pg_catalog.now() AT TIME ZONE 'Europe/Madrid')::date;
            BEGIN
                IF NOT EXISTS (
                    SELECT 1 FROM public."EvidenciasInbound" e
                    JOIN public."ParticipacionesContratoAcceso" p ON p."TenantId" = e."TenantId"
                         AND p."ContratoAccesoId" = e."ContratoAccesoId" AND p."TenantContratistaId" = e."TenantOrigenId"
                    WHERE e."TenantId" = NEW."TenantId" AND e."ContratoAccesoId" = NEW."ContratoAccesoId"
                      AND e."DocumentoOrigenId" = NEW."DocumentoOrigenId" AND e."TenantOrigenId" = NEW."TenantOrigenId"
                      AND NOT e."EstaEliminado" AND e."SubidoEnUtc" IS NULL AND NOT e."EsRevalidacionPorCorte"
                      AND NOT p."EstaEliminado" AND p."FechaAlta" <= hoy
                      AND (p."Estado" = 'Activa' OR (p."Estado" = 'Retirada' AND hoy < p."FechaRetirada"))
                      AND NEW."SubidoEnUtc" > p."CorteRequisitosEnUtc") THEN
                    RAISE EXCEPTION 'No procede revalidar el documento tras el corte.'
                        USING ERRCODE = 'check_violation', CONSTRAINT = 'TR_EvidenciasInbound_RevalidacionPorCorte';
                END IF;
                RETURN NEW;
            END;
            $$;
            REVOKE ALL ON FUNCTION public.evidencia_inbound_revalidacion_por_corte()
                FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
            CREATE TRIGGER "TR_EvidenciasInbound_RevalidacionPorCorte"
                BEFORE INSERT ON public."EvidenciasInbound" FOR EACH ROW WHEN (NEW."EsRevalidacionPorCorte")
                EXECUTE FUNCTION public.evidencia_inbound_revalidacion_por_corte();
            """.ReplaceLineEndings("\n"));
        migrationBuilder.Sql(Requerimientos(conReingreso: true));

        // La fecha de validación puede cambiar. Un documento anterior, incluso si se validó después
        // de salir de la cola, no acredita. La función sigue ocultando toda conclusión de salud aceptada.
        // Exceptuar el «No apto» permitiría deducir la conclusión de salud al ver qué rechazo sigue visible tras el corte.
        const string tenantTec = """pa."TenantContratistaId" = v_tec""";
        migrationBuilder.Sql(UnaSolaVez(VeredictosAnteriores, tenantTec, tenantTec + """

                                      AND (pa."CorteRequisitosEnUtc" IS NULL OR e."SubidoEnUtc" > pa."CorteRequisitosEnUtc")
                                      AND (e."SubidoEnUtc" IS NOT NULL OR NOT EXISTS (
                                          SELECT 1 FROM public."EvidenciasInbound" r
                                           WHERE r."TenantId" = e."TenantId" AND r."ContratoAccesoId" = e."ContratoAccesoId"
                                             AND r."TenantOrigenId" = e."TenantOrigenId" AND r."DocumentoOrigenId" = e."DocumentoOrigenId"
                                             AND r."EsRevalidacionPorCorte"))
            """.ReplaceLineEndings("\n")));
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // PostgreSQL valida todas las filas, incluidas las ocultas por RLS, y conserva el bloqueo de
        // cada tabla hasta el fin de la transacción. Al quitar las columnas se eliminan también estos CHECK.
        migrationBuilder.AddCheckConstraint(
            name: "CK_Reversion_SinReingreso", table: "ParticipacionesContratoAcceso",
            sql: """
            "TratamientoReingreso" IS NULL AND "ReingresoEnUtc" IS NULL AND "ReingresoPorUsuarioId" IS NULL
            AND "CorteRequisitosEnUtc" IS NULL AND "TratamientoCorte" IS NULL
            """.ReplaceLineEndings("\n"));
        migrationBuilder.AddCheckConstraint(
            name: "CK_Reversion_SinFechaNiRevalidacion", table: "EvidenciasInbound",
            sql: "\"SubidoEnUtc\" IS NULL AND NOT \"EsRevalidacionPorCorte\"");

        migrationBuilder.Sql(VeredictosAnteriores);
        migrationBuilder.Sql(Requerimientos(conReingreso: false));
        migrationBuilder.Sql("""
            DROP TRIGGER "TR_EvidenciasInbound_RevalidacionPorCorte" ON public."EvidenciasInbound";
            DROP FUNCTION public.evidencia_inbound_revalidacion_por_corte();
            """.ReplaceLineEndings("\n"));
        migrationBuilder.DropIndex(IndiceOriginal, "EvidenciasInbound");
        migrationBuilder.CreateIndex(IndiceOriginal, "EvidenciasInbound",
            new[] { "TenantId", "ContratoAccesoId", "DocumentoOrigenId" }, unique: true);
        migrationBuilder.DropColumn(name: "EsRevalidacionPorCorte", table: "EvidenciasInbound");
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
