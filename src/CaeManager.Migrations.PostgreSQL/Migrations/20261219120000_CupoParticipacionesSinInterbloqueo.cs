using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>
    /// Issue 734: la clave ajena de una Participación nueva ya tiene <c>FOR KEY SHARE</c> sobre su contrato de acceso cuando el
    /// disparador del cupo pide el suyo. Con <c>FOR UPDATE</c>, dos altas simultáneas se esperaban entre sí (40P01).
    /// <c>FOR NO KEY UPDATE</c> convive con la clave ajena y sigue excluyendo a otra alta con Participación padre y a todo
    /// UPDATE del contrato. Es lo único que cambia en la función.
    /// </summary>
    public partial class CupoParticipacionesSinInterbloqueo : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql(Funcion("FOR NO KEY UPDATE"));

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql(Funcion("FOR UPDATE"));

        // CREATE OR REPLACE conserva el propietario, los permisos y los disparadores.
        private static string Funcion(string bloqueo) => $$"""
        CREATE OR REPLACE FUNCTION public.app_guardar_cadena_participaciones() RETURNS trigger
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
             WHERE c."TenantId" = NEW."TenantId" AND c."Id" = contrato {{bloqueo}};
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
        """.ReplaceLineEndings("\n");
    }
}
