using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <inheritdoc />
    public partial class VigenciaRiesgoContrato : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                -- La conexión del Tenant solo puede leer el catálogo. Las dos rutas comparten la
                -- misma clave sin conceder UPDATE sobre las filas de Plataforma.
                CREATE FUNCTION public.app_proteger_vigencia_riesgo_contrato() RETURNS trigger
                LANGUAGE plpgsql VOLATILE SECURITY INVOKER SET search_path = pg_catalog, pg_temp AS $$
                BEGIN
                    IF TG_TABLE_NAME = 'CatalogoRiesgos' THEN
                        PERFORM pg_catalog.pg_advisory_xact_lock(
                            pg_catalog.hashtextextended('inbound.riesgo_catalogo:' || OLD."Id"::text, 0));
                        IF TG_OP = 'DELETE' THEN
                            RETURN OLD;
                        END IF;
                        RETURN NEW;
                    END IF;

                    -- Un descarte sigue siendo posible tras la retirada del catálogo.
                    IF TG_OP = 'UPDATE' AND NOT NEW."Validado" THEN
                        RETURN NEW;
                    END IF;
                    PERFORM pg_catalog.pg_advisory_xact_lock_shared(
                        pg_catalog.hashtextextended('inbound.riesgo_catalogo:' || NEW."RiesgoId"::text, 0));
                    -- La función volátil vuelve a leer tras la espera en READ COMMITTED.
                    IF pg_catalog.current_setting('transaction_isolation') <> 'read committed'
                        OR NOT EXISTS (SELECT 1 FROM public."CatalogoRiesgos" c
                                       WHERE c."Id" = NEW."RiesgoId" AND c."Activo") THEN
                        RAISE EXCEPTION 'No se puede proponer o validar este riesgo del catálogo.'
                            USING ERRCODE = '23514', CONSTRAINT = 'CK_RiesgosContrato_CatalogoVigente';
                    END IF;
                    RETURN NEW;
                END;
                $$;
                REVOKE ALL ON FUNCTION public.app_proteger_vigencia_riesgo_contrato()
                    FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
                CREATE TRIGGER "TR_CatalogoRiesgos_Vigencia" BEFORE UPDATE OF "Activo" OR DELETE
                    ON public."CatalogoRiesgos" FOR EACH ROW EXECUTE FUNCTION public.app_proteger_vigencia_riesgo_contrato();
                CREATE TRIGGER "TR_RiesgosContrato_CatalogoVigente" BEFORE INSERT OR UPDATE OF "Validado"
                    ON public."RiesgosContrato" FOR EACH ROW EXECUTE FUNCTION public.app_proteger_vigencia_riesgo_contrato();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP TRIGGER "TR_RiesgosContrato_CatalogoVigente" ON public."RiesgosContrato";
                DROP TRIGGER "TR_CatalogoRiesgos_Vigencia" ON public."CatalogoRiesgos";
                DROP FUNCTION public.app_proteger_vigencia_riesgo_contrato();
                """);
        }
    }
}
