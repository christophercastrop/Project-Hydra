using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using static CaeManager.Migrations.PostgreSQL.Migrations.LecturaInboundPorParticipacion;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <inheritdoc />
    public partial class EdicionGeneralRequisitoInbound : Migration
    {
        // Se reutiliza el cuerpo publicado, sin alterar las migraciones anteriores ni los permisos.
        private static string Funcion(Migration migracion, string nombre, string fin)
        {
            var inicio = $"CREATE FUNCTION public.{nombre}()";
            var sql = migracion.UpOperations.OfType<SqlOperation>()
                .Single(op => op.Sql.Contains(inicio, StringComparison.Ordinal)).Sql.ReplaceLineEndings("\n");
            var desde = sql.IndexOf(inicio, StringComparison.Ordinal);
            var hasta = sql.IndexOf(fin, desde, StringComparison.Ordinal);
            if (hasta < 0)
                throw new InvalidOperationException($"No se encuentra el final de {nombre}.");
            return UnaSolaVez(sql[desde..(hasta + fin.Length)], "CREATE FUNCTION ", "CREATE OR REPLACE FUNCTION ");
        }

        private static string Orden => Funcion(new OrdenAltaYRevisionesRequisitoInbound(),
            "app_inbound_orden_edicion_requisito", "$func$;");
        private static string Version => Funcion(new OrdenAltaYRevisionesRequisitoInbound(),
            "app_inbound_comprobar_version_plantilla", "$version$;");
        private static string Proteger => Funcion(new RevalidacionPorRequisitoInbound(),
            "app_proteger_revalidacion_inbound", "$guardia$;");

        private static string OrdenConEdicionGeneral()
        {
            var sql = UnaSolaVez(Orden, "corte bigint;", "corte bigint; general boolean; marca uuid;");
            sql = UnaSolaVez(sql, "OR NEW.\"VersionSoloAltasPosteriores\" IS NOT NULL THEN",
                "OR NEW.\"VersionSoloAltasPosteriores\" IS NOT NULL OR NEW.\"VersionTambienExistentes\" IS NOT NULL THEN");
            sql = UnaSolaVez(sql, "IF NEW.\"VersionSoloAltasPosteriores\" IS NULL AND OLD.\"VersionSoloAltasPosteriores\" IS NULL THEN", """
                general := NEW."VersionTambienExistentes" IS DISTINCT FROM OLD."VersionTambienExistentes";
                IF general THEN
                    IF NEW."VersionSoloAltasPosteriores" IS DISTINCT FROM OLD."VersionSoloAltasPosteriores"
                       OR NEW."VersionTambienExistentes" IS NULL
                       OR NEW."VersionTambienExistentes" IS NOT DISTINCT FROM OLD."VersionSoloAltasPosteriores"
                       OR EXISTS (SELECT 1 FROM jsonb_array_elements(OLD."HistorialEdiciones") x
                                   WHERE x ->> 'RevisionAplicadaId' = NEW."VersionTambienExistentes"::text) THEN
                        RAISE EXCEPTION 'La edición general exige una sola versión nueva.' USING ERRCODE = '23514';
                    END IF;
                    IF NOT coalesce(public.app_ctx_valido(), false) OR public.app_ctx_usuario_id() IS NULL
                       OR NEW."TenantId" IS DISTINCT FROM public.app_ctx_tenant_id()
                       OR NOT has_table_privilege(current_user, 'public."RevalidacionesRequisitoInbound"', 'INSERT') THEN
                        RAISE EXCEPTION 'La edición general requiere poder abrir revalidaciones.' USING ERRCODE = '42501';
                    END IF;
                END IF;
                marca := CASE WHEN general THEN NEW."VersionTambienExistentes" ELSE NEW."VersionSoloAltasPosteriores" END;
                IF NOT general AND NEW."VersionTambienExistentes" IS NULL
                   AND NEW."VersionSoloAltasPosteriores" IS NULL AND OLD."VersionSoloAltasPosteriores" IS NULL THEN
                """);
            sql = UnaSolaVez(sql, "IF NEW.\"VersionSoloAltasPosteriores\" IS NOT DISTINCT FROM OLD.\"VersionSoloAltasPosteriores\" THEN",
                "IF NOT general AND NEW.\"VersionSoloAltasPosteriores\" IS NOT DISTINCT FROM OLD.\"VersionSoloAltasPosteriores\" THEN");
            sql = UnaSolaVez(sql, "IF foto IS NOT DISTINCT FROM", """
                IF NOT (general AND (OLD."HistorialEdiciones" -> -1 ->> 'TambienExistentes') IS NOT DISTINCT FROM 'false')
                   AND foto IS NOT DISTINCT FROM
                """);
            sql = UnaSolaVez(sql, "OR NEW.\"VersionSoloAltasPosteriores\" IS NULL\n", "OR marca IS NULL\n");
            sql = UnaSolaVez(sql, "OR NEW.\"VersionSoloAltasPosteriores\" = '00000000-0000-0000-0000-000000000000'::uuid",
                "OR marca = '00000000-0000-0000-0000-000000000000'::uuid");
            return UnaSolaVez(sql, "'TambienExistentes', false",
                "'TambienExistentes', general, 'RevisionAplicadaId', CASE WHEN general THEN marca END").ReplaceLineEndings("\n");
        }

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "VersionTambienExistentes",
                table: "RequisitosPlantilla",
                type: "uuid",
                nullable: true);

            migrationBuilder.Sql(OrdenConEdicionGeneral());
            migrationBuilder.Sql(UnaSolaVez(Version, "p.\"Version\" = NEW.\"VersionSoloAltasPosteriores\"", """
                p."Version" = CASE WHEN NEW."VersionTambienExistentes" IS DISTINCT FROM OLD."VersionTambienExistentes"
                                    THEN NEW."VersionTambienExistentes" ELSE NEW."VersionSoloAltasPosteriores" END
                """));
            migrationBuilder.Sql("""
                CREATE CONSTRAINT TRIGGER "TR_RequisitosPlantilla_VersionGeneral"
                    AFTER UPDATE ON public."RequisitosPlantilla"
                    DEFERRABLE INITIALLY DEFERRED FOR EACH ROW
                    WHEN (NEW."VersionTambienExistentes" IS DISTINCT FROM OLD."VersionTambienExistentes")
                    EXECUTE FUNCTION public.app_inbound_comprobar_version_plantilla();
                """);

            // Deshacer y descartar siguen disponibles aunque se haya vuelto a editar el requisito.
            migrationBuilder.Sql(UnaSolaVez(Proteger, "IF NOT EXISTS (", """
                IF NOT EXISTS (
                    SELECT 1 FROM public."RequisitosPlantilla" r
                    JOIN public."PlantillasRequisitos" p ON p."TenantId" = r."TenantId" AND p."Id" = r."PlantillaId"
                    WHERE r."TenantId" = solicitud."TenantId" AND r."Id" = solicitud."RequisitoId"
                      AND r."VersionTambienExistentes" = solicitud."RevisionId" AND r."Activo"
                      AND p."Activa" AND NOT p."EstaEliminado"
                    FOR SHARE OF r, p
                ) THEN
                    RAISE EXCEPTION 'La revisión general ya no está vigente.' USING ERRCODE = '23514', CONSTRAINT = 'TR_Revalidacion_Revision';
                END IF;
                IF NOT EXISTS (
                """.ReplaceLineEndings("\n")));
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $aislamiento$
                BEGIN
                    IF current_setting('transaction_isolation') <> 'read committed' THEN
                        RAISE EXCEPTION 'La reversión requiere READ COMMITTED.' USING ERRCODE = '25000';
                    END IF;
                END
                $aislamiento$;
                LOCK TABLE public."RequisitosPlantilla" IN ACCESS EXCLUSIVE MODE;
                ALTER TABLE ONLY public."RequisitosPlantilla" NO FORCE ROW LEVEL SECURITY;
                DO $migracion$
                BEGIN
                    IF pg_catalog.row_security_active('public."RequisitosPlantilla"'::regclass)
                       OR EXISTS (SELECT 1 FROM public."RequisitosPlantilla" WHERE "VersionTambienExistentes" IS NOT NULL) THEN
                        RAISE EXCEPTION 'No se pueden descartar revisiones generales.' USING ERRCODE = '23514';
                    END IF;
                END
                $migracion$;
                ALTER TABLE ONLY public."RequisitosPlantilla" FORCE ROW LEVEL SECURITY;
                DROP TRIGGER "TR_RequisitosPlantilla_VersionGeneral" ON public."RequisitosPlantilla";
                """);
            migrationBuilder.Sql(Proteger);
            migrationBuilder.Sql(Version);
            migrationBuilder.Sql(Orden);

            migrationBuilder.DropColumn(
                name: "VersionTambienExistentes",
                table: "RequisitosPlantilla");
        }
    }
}
