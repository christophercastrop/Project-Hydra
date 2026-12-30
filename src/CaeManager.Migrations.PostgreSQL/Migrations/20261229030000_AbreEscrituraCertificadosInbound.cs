using Microsoft.EntityFrameworkCore.Migrations;

namespace CaeManager.Migrations.PostgreSQL.Migrations;

public partial class AbreEscrituraCertificadosInbound : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(PropietarioFuncionesInbound.Comprobar);
        // El historial acredita el esquema, nunca los lectores en servicio. El relevo
        // declara lo comprobado para esta base en la conexión sin pool del migrador.
        migrationBuilder.Sql("""
            DO $apertura$
            BEGIN
                IF pg_catalog.current_setting('talveg.inbound_04', true) IS DISTINCT FROM
                   ('sin_anteriores_al_corte_3:' || pg_catalog.current_database()) THEN
                    RAISE EXCEPTION 'No consta la retirada de todas las instancias anteriores al corte 3 para esta base.'
                        USING ERRCODE = 'P0402';
                END IF;

                LOCK TABLE public."EvidenciasInbound" IN ACCESS EXCLUSIVE MODE;
                IF NOT EXISTS (SELECT FROM public."__EFMigrationsHistory"
                                WHERE "MigrationId" = '20261229010300_AnadeCorreccionEvidenciasInbound')
                   OR pg_catalog.has_function_privilege('cae_app_runtime',
                        pg_catalog.to_regprocedure('public.app_inbound_tce_asignaciones_confirmadas_para_cupo(uuid,uuid,uuid)'),
                        'EXECUTE') IS NOT TRUE
                   OR (SELECT count(*) FROM pg_catalog.pg_trigger
                        WHERE tgrelid = 'public."EvidenciasInbound"'::regclass
                          AND tgenabled IN ('O','A') AND NOT tgisinternal
                          AND tgfoid = pg_catalog.to_regprocedure('public.evidencia_inbound_correccion()')
                          -- tgtype suma ROW (1), BEFORE (2) e INSERT (4) o UPDATE (16).
                          AND ((tgname = 'TR_EvidenciasInbound_Correccion' AND tgtype = 7)
                            OR (tgname = 'TR_EvidenciasInbound_Corregida' AND tgtype = 19))) <> 2
                   OR NOT EXISTS (SELECT FROM pg_catalog.pg_trigger
                                   WHERE tgrelid = 'public."EvidenciasInbound"'::regclass
                                     AND tgname = 'TR_EvidenciasInbound_04' AND tgenabled IN ('O','A')
                                     AND NOT tgisinternal AND tgtype = 23 AND tgqual IS NULL
                                     AND pg_catalog.cardinality(tgattr) = 0
                                     AND tgfoid = pg_catalog.to_regprocedure('public.evidencia_inbound_04_cerrada()')) THEN
                    RAISE EXCEPTION 'Falta el cierre de 04, la protección de correcciones o la lectura de cupo del corte 3.'
                        USING ERRCODE = 'P0403';
                END IF;
                DROP TRIGGER "TR_EvidenciasInbound_04" ON public."EvidenciasInbound";
            END
            $apertura$;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // Cerrar no requiere acreditar el relevo. Las correcciones ya escritas
        // siguen necesitando un lector compatible, incluso con el cierre repuesto.
        migrationBuilder.Sql(PropietarioFuncionesInbound.Comprobar);
        migrationBuilder.Sql("""LOCK TABLE public."EvidenciasInbound" IN ACCESS EXCLUSIVE MODE;""");
        migrationBuilder.Sql(CorreccionEvidenciasInbound.CerrarEscritura);
    }
}
