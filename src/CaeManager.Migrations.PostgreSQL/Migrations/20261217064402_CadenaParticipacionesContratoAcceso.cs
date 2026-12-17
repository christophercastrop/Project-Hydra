using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <inheritdoc />
    public partial class CadenaParticipacionesContratoAcceso : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "ParticipacionPadreId",
                table: "ParticipacionesContratoAcceso",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddUniqueConstraint(
                name: "AK_ParticipacionesContratoAcceso_TenantId_ContratoAccesoId_Id",
                table: "ParticipacionesContratoAcceso",
                columns: new[] { "TenantId", "ContratoAccesoId", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_ParticipacionesContratoAcceso_TenantId_ContratoAccesoId_Par~",
                table: "ParticipacionesContratoAcceso",
                columns: new[] { "TenantId", "ContratoAccesoId", "ParticipacionPadreId" });

            migrationBuilder.AddForeignKey(
                name: "FK_ParticipacionesContratoAcceso_ParticipacionesContratoAcceso~",
                table: "ParticipacionesContratoAcceso",
                columns: new[] { "TenantId", "ContratoAccesoId", "ParticipacionPadreId" },
                principalTable: "ParticipacionesContratoAcceso",
                principalColumns: new[] { "TenantId", "ContratoAccesoId", "Id" },
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.Sql("""
                CREATE FUNCTION public.app_guardar_cadena_participaciones() RETURNS trigger
                LANGUAGE plpgsql SECURITY INVOKER SET search_path = pg_catalog, pg_temp AS $cadena$
                DECLARE
                    contrato uuid;
                    limite integer;
                    cupo integer;
                    alta date;
                    valida boolean;
                BEGIN
                    IF TG_TABLE_NAME = 'ContratosAcceso' THEN
                        contrato := NEW."Id";
                        IF NEW."NivelMaxSubcontrata" IS NOT DISTINCT FROM OLD."NivelMaxSubcontrata"
                           AND NEW."CupoSubcontratas" IS NOT DISTINCT FROM OLD."CupoSubcontratas" THEN
                            RETURN NEW;
                        END IF;
                    ELSE
                        contrato := NEW."ContratoAccesoId";
                        IF TG_OP = 'INSERT' THEN
                            IF NEW."ParticipacionPadreId" IS NULL THEN
                                RETURN NEW;
                            END IF;
                            IF NEW."Estado" <> 'Activa' OR NEW."EstaEliminado" THEN
                                RAISE EXCEPTION 'La Participación debe nacer activa.'
                                    USING ERRCODE = '23514', CONSTRAINT = 'CK_Participacion_Cadena';
                            END IF;
                            alta := NEW."FechaAlta";
                        ELSIF NEW."ParticipacionPadreId" IS DISTINCT FROM OLD."ParticipacionPadreId" THEN
                            RAISE EXCEPTION 'La Participación padre es inmutable.'
                                USING ERRCODE = '23514', CONSTRAINT = 'CK_Participacion_Cadena';
                        END IF;
                    END IF;
                    IF current_setting('transaction_isolation') <> 'read committed' THEN
                        RAISE EXCEPTION 'La cadena requiere READ COMMITTED.' USING ERRCODE = '25000';
                    END IF;
                    -- Serializar las altas y bajas del mismo contrato antes de tomar la instantánea del recuento.
                    SELECT coalesce(c."NivelMaxSubcontrata", 3), c."CupoSubcontratas" INTO STRICT limite, cupo
                      FROM public."ContratosAcceso" c
                     WHERE c."TenantId" = NEW."TenantId" AND c."Id" = contrato FOR UPDATE;
                    IF TG_TABLE_NAME = 'ParticipacionesContratoAcceso' AND TG_OP = 'UPDATE' THEN
                        IF EXISTS (SELECT 1 FROM public."ParticipacionesContratoAcceso" h
                            WHERE h."TenantId" = NEW."TenantId" AND h."ContratoAccesoId" = contrato
                              AND h."ParticipacionPadreId" = NEW."Id" AND NOT h."EstaEliminado"
                              AND h."Estado" <> 'Anulada'
                              AND (NEW."Estado" = 'Anulada' OR NEW."EstaEliminado"
                                OR (NEW."Estado" = 'Retirada' AND (h."Estado" = 'Activa' OR h."FechaRetirada" > NEW."FechaRetirada")))) THEN
                            RAISE EXCEPTION 'Hay Participaciones dependientes.'
                                USING ERRCODE = '23514', CONSTRAINT = 'CK_Participacion_Cadena';
                        END IF;
                    END IF;
                    WITH RECURSIVE activas AS (
                        SELECT p."Id", p."ParticipacionPadreId", p."FechaAlta"
                          FROM public."ParticipacionesContratoAcceso" p
                         WHERE p."TenantId" = NEW."TenantId" AND p."ContratoAccesoId" = contrato
                           AND p."Estado" = 'Activa' AND NOT p."EstaEliminado"
                    ), cadena AS (
                        SELECT a.*, 0 AS nivel FROM activas a WHERE a."ParticipacionPadreId" IS NULL
                        UNION ALL
                        SELECT h.*, p.nivel + 1 FROM cadena p JOIN activas h ON h."ParticipacionPadreId" = p."Id"
                         WHERE p.nivel < limite AND p."FechaAlta" <= h."FechaAlta"
                    )
                    SELECT count(*) = (SELECT count(*) FROM activas)
                       AND (cupo IS NULL OR count(*) FILTER (WHERE nivel > 0) <= cupo)
                      INTO valida FROM cadena;
                    IF NOT valida THEN
                        RAISE EXCEPTION 'Revisa la cadena, el nivel máximo y el cupo de Empresas subcontratadas.'
                            USING ERRCODE = '23514', CONSTRAINT = 'CK_Participacion_Cadena';
                    END IF;
                    IF alta IS NOT NULL AND cupo IS NOT NULL AND EXISTS (
                        WITH tramos AS (
                            SELECT greatest(alta, p."FechaAlta") AS inicio, p."FechaRetirada" AS fin
                              FROM public."ParticipacionesContratoAcceso" p
                             WHERE p."TenantId" = NEW."TenantId" AND p."ContratoAccesoId" = contrato
                               AND p."ParticipacionPadreId" IS NOT NULL AND NOT p."EstaEliminado" AND p."Estado" <> 'Anulada'
                               AND (p."FechaRetirada" IS NULL OR p."FechaRetirada" > alta)
                        ), cambios AS (
                            SELECT inicio AS dia, 1 AS cantidad FROM tramos
                            UNION ALL SELECT fin, -1 FROM tramos WHERE fin IS NOT NULL
                        ), ocupacion AS (
                            SELECT sum(sum(cantidad)) OVER (ORDER BY dia) AS plazas FROM cambios GROUP BY dia
                        )
                        SELECT 1 FROM ocupacion WHERE plazas > cupo) THEN
                        RAISE EXCEPTION 'Se supera el cupo durante la vigencia solicitada.'
                            USING ERRCODE = '23514', CONSTRAINT = 'CK_Participacion_Cadena';
                    END IF;
                    RETURN NEW;
                END
                $cadena$;
                REVOKE ALL ON FUNCTION public.app_guardar_cadena_participaciones() FROM PUBLIC;
                CREATE TRIGGER "TR_ParticipacionesContratoAcceso_Cadena"
                    AFTER INSERT OR UPDATE OF "ParticipacionPadreId", "Estado", "FechaRetirada", "EstaEliminado"
                    ON public."ParticipacionesContratoAcceso"
                    FOR EACH ROW EXECUTE FUNCTION public.app_guardar_cadena_participaciones();
                CREATE TRIGGER "TR_ContratosAcceso_Cadena"
                    AFTER UPDATE OF "NivelMaxSubcontrata", "CupoSubcontratas" ON public."ContratosAcceso"
                    FOR EACH ROW EXECUTE FUNCTION public.app_guardar_cadena_participaciones();
                """.ReplaceLineEndings("\n"));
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
                LOCK TABLE public."ContratosAcceso", public."ParticipacionesContratoAcceso" IN ACCESS EXCLUSIVE MODE;
                ALTER TABLE ONLY public."ParticipacionesContratoAcceso" NO FORCE ROW LEVEL SECURITY;
                DO $migracion$
                BEGIN
                    IF pg_catalog.row_security_active('public."ParticipacionesContratoAcceso"'::regclass)
                       OR EXISTS (SELECT 1 FROM public."ParticipacionesContratoAcceso" WHERE "ParticipacionPadreId" IS NOT NULL) THEN
                        RAISE EXCEPTION 'No se pueden descartar las cadenas de subcontratación.' USING ERRCODE = '23514';
                    END IF;
                END
                $migracion$;
                ALTER TABLE ONLY public."ParticipacionesContratoAcceso" FORCE ROW LEVEL SECURITY;
                DROP TRIGGER "TR_ContratosAcceso_Cadena" ON public."ContratosAcceso";
                DROP TRIGGER "TR_ParticipacionesContratoAcceso_Cadena" ON public."ParticipacionesContratoAcceso";
                DROP FUNCTION public.app_guardar_cadena_participaciones();
                """.ReplaceLineEndings("\n"));

            migrationBuilder.DropForeignKey(
                name: "FK_ParticipacionesContratoAcceso_ParticipacionesContratoAcceso~",
                table: "ParticipacionesContratoAcceso");

            migrationBuilder.DropUniqueConstraint(
                name: "AK_ParticipacionesContratoAcceso_TenantId_ContratoAccesoId_Id",
                table: "ParticipacionesContratoAcceso");

            migrationBuilder.DropIndex(
                name: "IX_ParticipacionesContratoAcceso_TenantId_ContratoAccesoId_Par~",
                table: "ParticipacionesContratoAcceso");

            migrationBuilder.DropColumn(
                name: "ParticipacionPadreId",
                table: "ParticipacionesContratoAcceso");
        }
    }
}
