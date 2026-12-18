using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using static CaeManager.Migrations.PostgreSQL.Migrations.LecturaInboundPorParticipacion;

namespace CaeManager.Migrations.PostgreSQL.Migrations;

[DbContext(typeof(CaeManagerDbContext))]
[Migration("20261218070000_OriginalValidadoInbound")]
public sealed class OriginalValidadoInbound : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(PropietarioFuncionesInbound.Comprobar);
        migrationBuilder.AddColumn<Guid>("EvidenciaAnteriorId", "EvidenciasInbound", type: "uuid", nullable: true);
        migrationBuilder.CreateIndex("IX_EvidenciasInbound_TenantOrigenId_DocumentoOrigenId", "EvidenciasInbound",
            new[] { "TenantOrigenId", "DocumentoOrigenId" });

        migrationBuilder.AddColumn<bool>("ComprobarCondicionesInbound", "Documentos", type: "boolean", nullable: true);

        // El valorador solo dispone de evidencias del Tenant TCE. La misma función reconstruye las
        // anteriores y calcula el vínculo al insertar desde cualquiera de las dos ranuras. No acepta
        // un id aportado por quien escribe ni devuelve identificadores de originales de otro Tenant.
        migrationBuilder.Sql("""
            CREATE FUNCTION public.app_inbound_enlazar_evidencia()
            RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER
            SET search_path TO 'pg_catalog', 'pg_temp'
            AS $$
            BEGIN
                NEW."EvidenciaAnteriorId" := NULL;
                IF NEW."SoloConclusionAptitud" OR NEW."EstaEliminado" THEN
                    RETURN NEW;
                END IF;
                IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles
                                WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                    RAISE EXCEPTION 'No se puede comprobar la cadena documental.' USING ERRCODE = '42501';
                END IF;

                -- Solo el migrador ejecuta la reconstrucción por UPDATE. En altas, comprobar la misma
                -- lectura que habilita el listado antes de consultar la cadena del Tenant propietario.
                IF TG_OP = 'INSERT' THEN
                    IF NOT COALESCE(public.app_ctx_valido(), false)
                       OR public.app_ctx_tenant_id() IS DISTINCT FROM NEW."TenantId"
                       OR public.app_ctx_usuario_id() IS NULL THEN
                        RETURN NEW;
                    END IF;
                    IF NOT EXISTS (
                        SELECT 1 FROM public.app_inbound_lectura_del_contrato(
                            NEW."TenantId", NEW."ContratoAccesoId", (pg_catalog.now() AT TIME ZONE 'Europe/Madrid')::date) l
                         WHERE l.tenant_contratista = NEW."TenantOrigenId"
                           AND NEW."DocumentoOrigenId" IN (SELECT public.app_inbound_documentos_del_contrato(
                               l.tenant_contratista, NEW."TenantId", NEW."ContratoAccesoId", l.centro_id))
                    ) THEN
                        RETURN NEW;
                    END IF;
                END IF;

                -- El enlace explícito identifica la versión incluso antes de existir SubidoEnUtc.
                -- El tipo adjudicado solo interviene al elegir evidencia, nunca al atravesar X → Y → X.
                WITH RECURSIVE cadena AS (
                    SELECT d."Id", d."TipoDocumentoId", d."EmpresaId", ARRAY[d."Id"] AS ruta
                      FROM public."Documentos" d
                      JOIN public."TiposDocumento" t ON t."TenantId" = d."TenantId" AND t."Id" = d."TipoDocumentoId"
                      JOIN public."TiposDocumento" x ON x."TenantId" = NEW."TenantId" AND x."Id" = NEW."TipoDocumentoId"
                     WHERE d."TenantId" = NEW."TenantOrigenId" AND d."Id" = NEW."DocumentoOrigenId"
                       AND d."TrabajadorId" IS NOT DISTINCT FROM NEW."TrabajadorOrigenId"
                       AND NOT d."EstaEliminado" AND d."AnonimizadoEnUtc" IS NULL
                       AND NOT t."SoloConclusionAptitud" AND t."Sensibilidad" <> 'CategoriaEspecialSalud'
                       AND NOT x."SoloConclusionAptitud" AND x."Sensibilidad" <> 'CategoriaEspecialSalud'
                    UNION ALL
                    SELECT p."Id", c."TipoDocumentoId", c."EmpresaId", c.ruta || p."Id"
                      FROM cadena c
                      CROSS JOIN LATERAL (
                          SELECT d."Id", count(*) OVER () AS alternativas
                            FROM public."Documentos" d
                           WHERE d."TenantId" = NEW."TenantOrigenId" AND d."SustituidoPorDocumentoId" = c."Id"
                             AND d."TipoDocumentoId" = c."TipoDocumentoId"
                             AND d."TrabajadorId" IS NOT DISTINCT FROM NEW."TrabajadorOrigenId"
                             AND d."EmpresaId" IS NOT DISTINCT FROM c."EmpresaId"
                             AND NOT d."EstaEliminado" AND d."AnonimizadoEnUtc" IS NULL
                      ) p
                     WHERE p.alternativas = 1 AND NOT p."Id" = ANY(c.ruta)
                )
                SELECT a."Id" INTO NEW."EvidenciaAnteriorId"
                  FROM cadena c
                  JOIN public."EvidenciasInbound" a ON a."TenantId" = NEW."TenantId"
                   AND a."ContratoAccesoId" = NEW."ContratoAccesoId" AND a."TenantOrigenId" = NEW."TenantOrigenId"
                   AND a."DocumentoOrigenId" = c."Id" AND a."TipoDocumentoId" = NEW."TipoDocumentoId"
                   AND a."TrabajadorOrigenId" IS NOT DISTINCT FROM NEW."TrabajadorOrigenId"
                 WHERE cardinality(c.ruta) > 1 AND NOT a."EstaEliminado" AND NOT a."SoloConclusionAptitud"
                   AND a."Estado" = 'Aceptada'
                 ORDER BY cardinality(c.ruta), a."EsRevalidacionPorCorte" DESC, a."Id"
                 LIMIT 1;
                RETURN NEW;
            END;
            $$;
            REVOKE ALL ON FUNCTION public.app_inbound_enlazar_evidencia()
                FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
            CREATE TRIGGER reconstruir_evidencia_anterior BEFORE UPDATE OF "EvidenciaAnteriorId"
                ON public."EvidenciasInbound" FOR EACH ROW EXECUTE FUNCTION public.app_inbound_enlazar_evidencia();
            UPDATE public."EvidenciasInbound" e SET "EvidenciaAnteriorId" = NULL
             WHERE EXISTS (SELECT 1 FROM public."Documentos" p
                            WHERE p."TenantId" = e."TenantOrigenId" AND p."SustituidoPorDocumentoId" = e."DocumentoOrigenId");
            DROP TRIGGER reconstruir_evidencia_anterior ON public."EvidenciasInbound";
            CREATE TRIGGER enlazar_evidencia_anterior BEFORE INSERT ON public."EvidenciasInbound"
                FOR EACH ROW EXECUTE FUNCTION public.app_inbound_enlazar_evidencia();
            """);

        migrationBuilder.Sql(VeredictosConEnlace());

        // La ranura azul no sabe compensar el PDF firmado. Solo la nueva solicita el cotejo
        // en el UPDATE. La evidencia ya guarda su propia copia y fechas, incluso si está oculta.
        migrationBuilder.Sql("""
            CREATE FUNCTION public.app_inbound_impedir_edicion_original_validado()
            RETURNS trigger LANGUAGE plpgsql VOLATILE SECURITY INVOKER
            SET search_path TO 'pg_catalog', 'pg_temp'
            AS $$
            BEGIN
                -- Tras esperar el bloqueo del original, leer exactamente los veredictos visibles
                -- hoy para el Tenant TEC, con el mismo fin de participación, contrato y asignación.
                IF public.app_ctx_tenant_id() = OLD."TenantId" AND public.app_ctx_usuario_id() IS NOT NULL THEN
                    IF pg_catalog.current_setting('transaction_isolation') <> 'read committed' THEN
                        RAISE EXCEPTION 'El cotejo del original exige READ COMMITTED.' USING ERRCODE = '25000';
                    END IF;
                    IF EXISTS (SELECT 1 FROM public.app_inbound_tec_veredictos_v2() v
                                WHERE v."DocumentoOrigenId" = OLD."Id" AND v."Estado" = 'Aceptada') THEN
                        RAISE EXCEPTION 'Este documento se está usando en un requerimiento.'
                            USING ERRCODE = '23514', CONSTRAINT = 'CK_Documentos_OriginalValidado';
                    END IF;
                END IF;
                RETURN NEW;
            END;
            $$;
            REVOKE ALL ON FUNCTION public.app_inbound_impedir_edicion_original_validado()
                FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
            CREATE TRIGGER impedir_edicion_original_validado
            BEFORE UPDATE OF "ComprobarCondicionesInbound", "EstaEliminado" ON public."Documentos"
            FOR EACH ROW WHEN (
                (NOT OLD."EstaEliminado" AND NEW."EstaEliminado")
                OR (OLD."FechaEmision", OLD."FechaVencimiento", OLD."EstadoVigencia") IS DISTINCT FROM
                (NEW."FechaEmision", NEW."FechaVencimiento", NEW."EstadoVigencia")
                OR (OLD."ArchivoUrl" IS DISTINCT FROM NEW."ArchivoUrl"
                    AND NOT (OLD."AnonimizadoEnUtc" IS NULL AND NEW."AnonimizadoEnUtc" IS NOT NULL
                             AND NEW."ArchivoUrl" IS NULL AND NEW."Comentarios" IS NULL))
            )
            EXECUTE FUNCTION public.app_inbound_impedir_edicion_original_validado();
            """);
    }

    // Proyectar el enlace persistido únicamente entre dos filas que ya devuelve la función.
    // No exponer los identificadores de evidencia del Tenant TCE ni ampliar los permisos de azul.
    private static string VeredictosConEnlace()
    {
        var sql = new VeredictosTecPorNivel().UpOperations.OfType<SqlOperation>().Single().Sql
            .Replace("app_inbound_tec_veredictos_v2", "app_inbound_tec_veredictos_v3", StringComparison.Ordinal);
        sql = UnaSolaVez(sql, "\"Revisiones\" text)", "\"Revisiones\" text, \"DocumentoAnteriorId\" uuid)");
        sql = UnaSolaVez(sql, "RETURN QUERY", """
            RETURN QUERY
            WITH dictamenes(contrato, documento, tipo, estado, causa, motivo, fecha, emision, vencimiento,
                            tolerancia, revisiones, tenant, trabajador, evidencia, anterior) AS MATERIALIZED (
            """);
        sql = UnaSolaVez(sql, "FROM public.\"EvidenciasInbound\" e", """
            , e."TenantId", e."TrabajadorOrigenId", e."Id", e."EvidenciaAnteriorId"
            FROM public."EvidenciasInbound" e
            """);
        sql = UnaSolaVez(sql, "ORDER BY e.\"ContratoAccesoId\", e.\"DocumentoOrigenId\";", """
            )
            SELECT d.contrato, d.documento, d.tipo, d.estado, d.causa, d.motivo, d.fecha, d.emision,
                   d.vencimiento, d.tolerancia, d.revisiones, p.documento
              FROM dictamenes d LEFT JOIN dictamenes p
                ON p.evidencia = d.anterior AND p.tenant = d.tenant AND p.contrato = d.contrato
               AND p.tipo = d.tipo AND p.trabajador IS NOT DISTINCT FROM d.trabajador
             ORDER BY d.contrato, d.documento;
            """);
        return sql;
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // La versión anterior elegiría por vencimiento y podría reactivar la aceptación relevada.
        // El CHECK valida incluso las filas ocultas por RLS y bloquea escrituras hasta el fin del Down.
        migrationBuilder.AddCheckConstraint("CK_Reversion_SinSustitucionesAceptadas", "EvidenciasInbound",
            "\"EvidenciaAnteriorId\" IS NULL OR \"Estado\" <> 'Aceptada'");
        migrationBuilder.Sql("""
            DROP FUNCTION public.app_inbound_tec_veredictos_v3();
            DROP TRIGGER impedir_edicion_original_validado ON public."Documentos";
            DROP FUNCTION public.app_inbound_impedir_edicion_original_validado();
            DROP TRIGGER enlazar_evidencia_anterior ON public."EvidenciasInbound";
            DROP FUNCTION public.app_inbound_enlazar_evidencia();
            """);
        migrationBuilder.DropColumn("ComprobarCondicionesInbound", "Documentos");
        migrationBuilder.DropIndex("IX_EvidenciasInbound_TenantOrigenId_DocumentoOrigenId", "EvidenciasInbound");
        migrationBuilder.DropColumn("EvidenciaAnteriorId", "EvidenciasInbound");
    }
}
