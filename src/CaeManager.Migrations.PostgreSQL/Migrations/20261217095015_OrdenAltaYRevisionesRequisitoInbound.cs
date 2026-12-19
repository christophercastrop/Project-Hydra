using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <inheritdoc />
    public partial class OrdenAltaYRevisionesRequisitoInbound : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "HistorialEdiciones",
                table: "RequisitosPlantilla",
                type: "jsonb",
                nullable: false,
                defaultValueSql: "'[]'::jsonb");

            migrationBuilder.AddColumn<Guid>(
                name: "VersionSoloAltasPosteriores",
                table: "RequisitosPlantilla",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "OrdenAltaRequisitos",
                table: "ContratosAcceso",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.CreateIndex(
                name: "IX_ContratosAcceso_TenantId_OrdenAltaRequisitos",
                table: "ContratosAcceso",
                columns: new[] { "TenantId", "OrdenAltaRequisitos" },
                unique: true,
                filter: "\"OrdenAltaRequisitos\" > 0");

            migrationBuilder.Sql("""
                REVOKE SELECT ON TABLE public."RequisitosPlantilla" FROM cae_app_soporte;
                DO $permisos$
                DECLARE columnas text;
                BEGIN
                    SELECT string_agg(quote_ident(attname), ', ' ORDER BY attnum) INTO columnas
                      FROM pg_catalog.pg_attribute
                     WHERE attrelid = 'public."RequisitosPlantilla"'::regclass AND attnum > 0 AND NOT attisdropped
                       AND attname NOT IN ('HistorialEdiciones', 'VersionSoloAltasPosteriores');
                    EXECUTE format('GRANT SELECT (%s) ON TABLE public."RequisitosPlantilla" TO cae_app_soporte', columnas);
                END;
                $permisos$;

                -- Se conserva también el mayor corte grabado, incluso si se purgó físicamente el último contrato.
                CREATE INDEX "IX_RequisitosPlantilla_CorteHistorial"
                    ON public."RequisitosPlantilla" ("TenantId", (("HistorialEdiciones" -> -1 ->> 'HastaAltaInclusive')::bigint))
                    WHERE "HistorialEdiciones" <> '[]'::jsonb;

                CREATE FUNCTION public.app_inbound_orden_edicion_requisito() RETURNS trigger
                LANGUAGE plpgsql SECURITY INVOKER SET search_path TO 'pg_catalog', 'pg_temp' AS $func$
                DECLARE
                    corte bigint;
                    foto jsonb;
                    campos text[] := ARRAY['Origen', 'NivelOrigen', 'BaseNormativa', 'ReferenciaNormativa',
                        'ModoVigencia', 'VigenciaMeses', 'ToleranciaDias', 'BloqueaAcceso', 'BloqueaPago',
                        'Criterio', 'MesesAtrasLiquidacionSombra', 'PerfilLiquidacionSombra', 'SePideA',
                        'TiposContratacion', 'Equivalencias', 'AmbitoDocumento'];
                BEGIN
                    -- Con RLS, la política de aislamiento rechaza el traslado al comprobar la fila de destino.
                    IF TG_OP = 'UPDATE' AND NEW."TenantId" <> OLD."TenantId" AND NOT pg_catalog.row_security_active(TG_RELID) THEN
                        RAISE EXCEPTION 'No se puede trasladar un alta o requisito entre Tenants.' USING ERRCODE = '42501';
                    END IF;

                    IF TG_TABLE_NAME = 'ContratosAcceso' THEN
                        IF TG_OP = 'UPDATE' THEN
                            IF NEW."OrdenAltaRequisitos" IS DISTINCT FROM OLD."OrdenAltaRequisitos" THEN
                                RAISE EXCEPTION 'El orden de alta del contrato es inmutable.' USING ERRCODE = '23514';
                            END IF;
                            RETURN NEW;
                        END IF;
                    ELSE
                        IF TG_OP = 'INSERT' THEN
                            IF NEW."HistorialEdiciones" IS DISTINCT FROM '[]'::jsonb OR NEW."VersionSoloAltasPosteriores" IS NOT NULL THEN
                                RAISE EXCEPTION 'Un requisito nace sin revisiones.' USING ERRCODE = '23514';
                            END IF;
                            RETURN NEW;
                        END IF;
                        IF NEW."HistorialEdiciones" IS DISTINCT FROM OLD."HistorialEdiciones"
                            OR ROW(NEW."Id", NEW."PlantillaId", NEW."TipoDocumentoId", NEW."RequisitoBaseId", NEW."Entidad")
                            IS DISTINCT FROM ROW(OLD."Id", OLD."PlantillaId", OLD."TipoDocumentoId", OLD."RequisitoBaseId", OLD."Entidad") THEN
                            RAISE EXCEPTION 'La identidad y las revisiones anteriores son inmutables.' USING ERRCODE = '23514';
                        END IF;
                        -- Compatibilidad con altas y ediciones previas a la activación del versionado.
                        IF NEW."VersionSoloAltasPosteriores" IS NULL AND OLD."VersionSoloAltasPosteriores" IS NULL THEN
                            RETURN NEW;
                        END IF;
                        SELECT jsonb_object_agg(k, to_jsonb(OLD) -> k) INTO foto FROM unnest(campos) k;
                        IF NEW."VersionSoloAltasPosteriores" IS NOT DISTINCT FROM OLD."VersionSoloAltasPosteriores" THEN
                            IF foto IS DISTINCT FROM (SELECT jsonb_object_agg(k, to_jsonb(NEW) -> k) FROM unnest(campos) k) THEN
                                RAISE EXCEPTION 'Una edición requiere indicar a qué altas se aplica.' USING ERRCODE = '23514';
                            END IF;
                            RETURN NEW;
                        END IF;
                        IF foto IS NOT DISTINCT FROM (SELECT jsonb_object_agg(k, to_jsonb(NEW) -> k) FROM unnest(campos) k)
                            OR NEW."VersionSoloAltasPosteriores" IS NULL
                            OR NEW."VersionSoloAltasPosteriores" = '00000000-0000-0000-0000-000000000000'::uuid
                            OR NOT OLD."Activo" OR NOT NEW."Activo" THEN
                            RAISE EXCEPTION 'Versión de edición no válida.' USING ERRCODE = '23514';
                        END IF;
                    END IF;

                    IF current_setting('transaction_isolation') <> 'read committed' THEN
                        RAISE EXCEPTION 'El orden de altas y ediciones requiere READ COMMITTED.' USING ERRCODE = '25000';
                    END IF;
                    PERFORM pg_advisory_xact_lock(hashtextextended('inbound.orden_requisitos:' || NEW."TenantId"::text, 0));
                    SELECT greatest(0,
                        (SELECT max(c."OrdenAltaRequisitos") FROM public."ContratosAcceso" c
                          WHERE c."TenantId" = NEW."TenantId" AND c."OrdenAltaRequisitos" > 0),
                        (SELECT max((r."HistorialEdiciones" -> -1 ->> 'HastaAltaInclusive')::bigint)
                           FROM public."RequisitosPlantilla" r
                          WHERE r."TenantId" = NEW."TenantId" AND r."HistorialEdiciones" <> '[]'::jsonb))
                      INTO corte;
                    IF TG_TABLE_NAME = 'ContratosAcceso' THEN
                        NEW."OrdenAltaRequisitos" := corte + 1;
                    ELSE
                        NEW."HistorialEdiciones" := OLD."HistorialEdiciones" || jsonb_build_array(foto || jsonb_build_object(
                            'TenantId', OLD."TenantId", 'Id', OLD."Id", 'PlantillaId', OLD."PlantillaId",
                            'TipoDocumentoId', OLD."TipoDocumentoId", 'RequisitoBaseId', OLD."RequisitoBaseId",
                            'HastaAltaInclusive', corte, 'TambienExistentes', false));
                    END IF;
                    RETURN NEW;
                END;
                $func$;
                REVOKE ALL ON FUNCTION public.app_inbound_orden_edicion_requisito() FROM PUBLIC;
                CREATE TRIGGER "TR_ContratosAcceso_OrdenAlta"
                    BEFORE INSERT OR UPDATE OF "OrdenAltaRequisitos", "TenantId" ON public."ContratosAcceso"
                    FOR EACH ROW EXECUTE FUNCTION public.app_inbound_orden_edicion_requisito();
                CREATE TRIGGER "TR_RequisitosPlantilla_Historial"
                    BEFORE INSERT OR UPDATE ON public."RequisitosPlantilla"
                    FOR EACH ROW EXECUTE FUNCTION public.app_inbound_orden_edicion_requisito();

                -- EF puede escribir el requisito antes que la plantilla. Ambos deben proceder del mismo guardado.
                CREATE FUNCTION public.app_inbound_comprobar_version_plantilla() RETURNS trigger
                LANGUAGE plpgsql SECURITY INVOKER SET search_path TO 'pg_catalog', 'pg_temp' AS $version$
                BEGIN
                    IF NOT EXISTS (
                        SELECT 1 FROM public."PlantillasRequisitos" p
                        JOIN public."RequisitosPlantilla" r ON r."TenantId" = p."TenantId" AND r."PlantillaId" = p."Id"
                         WHERE p."TenantId" = NEW."TenantId" AND p."Id" = NEW."PlantillaId" AND r."Id" = NEW."Id"
                           AND p."Activa" AND NOT p."EstaEliminado" AND p.xmin = r.xmin
                           AND p."Version" = NEW."VersionSoloAltasPosteriores") THEN
                        RAISE EXCEPTION 'No coincide la revisión con el guardado de su plantilla.' USING ERRCODE = '23514';
                    END IF;
                    RETURN NULL;
                END;
                $version$;
                REVOKE ALL ON FUNCTION public.app_inbound_comprobar_version_plantilla() FROM PUBLIC;
                CREATE CONSTRAINT TRIGGER "TR_RequisitosPlantilla_Version"
                    AFTER UPDATE ON public."RequisitosPlantilla"
                    DEFERRABLE INITIALLY DEFERRED FOR EACH ROW
                    WHEN (NEW."VersionSoloAltasPosteriores" IS DISTINCT FROM OLD."VersionSoloAltasPosteriores")
                    EXECUTE FUNCTION public.app_inbound_comprobar_version_plantilla();
                """);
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
                END;
                $aislamiento$;
                LOCK TABLE public."ContratosAcceso", public."RequisitosPlantilla" IN ACCESS EXCLUSIVE MODE;
                ALTER TABLE ONLY public."RequisitosPlantilla" NO FORCE ROW LEVEL SECURITY;
                DO $control$
                BEGIN
                    IF pg_catalog.row_security_active('public."RequisitosPlantilla"'::regclass)
                       OR EXISTS (SELECT 1 FROM public."RequisitosPlantilla" WHERE "HistorialEdiciones" <> '[]'::jsonb) THEN
                        RAISE EXCEPTION 'No se pueden descartar revisiones de requisitos de los contratos.' USING ERRCODE = '23514';
                    END IF;
                END;
                $control$;
                ALTER TABLE ONLY public."RequisitosPlantilla" FORCE ROW LEVEL SECURITY;
                REVOKE SELECT ON TABLE public."RequisitosPlantilla" FROM cae_app_soporte;
                GRANT SELECT ON TABLE public."RequisitosPlantilla" TO cae_app_soporte;
                DROP TRIGGER "TR_RequisitosPlantilla_Version" ON public."RequisitosPlantilla";
                DROP FUNCTION public.app_inbound_comprobar_version_plantilla();
                DROP TRIGGER "TR_ContratosAcceso_OrdenAlta" ON public."ContratosAcceso";
                DROP TRIGGER "TR_RequisitosPlantilla_Historial" ON public."RequisitosPlantilla";
                DROP FUNCTION public.app_inbound_orden_edicion_requisito();
                DROP INDEX public."IX_RequisitosPlantilla_CorteHistorial";
                """);

            migrationBuilder.DropIndex(
                name: "IX_ContratosAcceso_TenantId_OrdenAltaRequisitos",
                table: "ContratosAcceso");

            migrationBuilder.DropColumn(
                name: "HistorialEdiciones",
                table: "RequisitosPlantilla");

            migrationBuilder.DropColumn(
                name: "VersionSoloAltasPosteriores",
                table: "RequisitosPlantilla");

            migrationBuilder.DropColumn(
                name: "OrdenAltaRequisitos",
                table: "ContratosAcceso");
        }
    }
}
