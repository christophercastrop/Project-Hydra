using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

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

        // Para las evidencias ya registradas, reconstruir solo cadenas inequívocas de originales
        // del mismo sujeto y tipo, sin enlazar datos de salud ni inferir sustituciones por fecha.
        migrationBuilder.Sql("""
            WITH RECURSIVE versiones AS (
                SELECT d."TenantId", d."Id", d."SustituidoPorDocumentoId", d."TipoDocumentoId",
                       d."TrabajadorId", d."EmpresaId", d."CreadoEnUtc",
                       count(*) OVER (PARTITION BY d."TenantId", d."SustituidoPorDocumentoId") AS alternativas
                  FROM public."Documentos" d
                  JOIN public."TiposDocumento" t ON t."TenantId" = d."TenantId" AND t."Id" = d."TipoDocumentoId"
                 WHERE NOT d."EstaEliminado" AND d."AnonimizadoEnUtc" IS NULL
                   AND NOT t."SoloConclusionAptitud" AND t."Sensibilidad" <> 'CategoriaEspecialSalud'
            ), cadena AS (
                SELECT e."Id" AS nueva, d.*, ARRAY[d."Id"] AS ruta
                  FROM public."EvidenciasInbound" e
                  JOIN versiones d ON d."TenantId" = e."TenantOrigenId" AND d."Id" = e."DocumentoOrigenId"
                   AND d."CreadoEnUtc" = e."SubidoEnUtc" AND d."TrabajadorId" IS NOT DISTINCT FROM e."TrabajadorOrigenId"
                  JOIN public."TiposDocumento" t ON t."TenantId" = e."TenantId" AND t."Id" = e."TipoDocumentoId"
                 WHERE NOT e."EstaEliminado" AND NOT e."SoloConclusionAptitud"
                   AND NOT t."SoloConclusionAptitud" AND t."Sensibilidad" <> 'CategoriaEspecialSalud'
                UNION ALL
                SELECT c.nueva, p.*, c.ruta || p."Id"
                  FROM cadena c JOIN versiones p ON p."TenantId" = c."TenantId" AND p."SustituidoPorDocumentoId" = c."Id"
                   AND p."TipoDocumentoId" = c."TipoDocumentoId" AND p."CreadoEnUtc" <= c."CreadoEnUtc"
                   AND p."TrabajadorId" IS NOT DISTINCT FROM c."TrabajadorId"
                   AND p."EmpresaId" IS NOT DISTINCT FROM c."EmpresaId"
                 WHERE p.alternativas = 1 AND NOT p."Id" = ANY(c.ruta)
            ), vinculos AS (
                SELECT DISTINCT ON (c.nueva) c.nueva, a."Id" AS anterior
                  FROM cadena c JOIN public."EvidenciasInbound" n ON n."Id" = c.nueva
                  JOIN public."EvidenciasInbound" a ON a."TenantId" = n."TenantId" AND a."ContratoAccesoId" = n."ContratoAccesoId"
                   AND a."TenantOrigenId" = c."TenantId" AND a."DocumentoOrigenId" = c."Id" AND a."SubidoEnUtc" = c."CreadoEnUtc"
                   AND a."TrabajadorOrigenId" IS NOT DISTINCT FROM c."TrabajadorId" AND a."TipoDocumentoId" = n."TipoDocumentoId"
                 WHERE cardinality(c.ruta) > 1 AND NOT a."EstaEliminado" AND NOT a."SoloConclusionAptitud"
                   AND a."Estado" = 'Aceptada' AND a."ValidadaEnUtc" <= n."SubidoEnUtc"
                 ORDER BY c.nueva, cardinality(c.ruta), a."Id"
            )
            UPDATE public."EvidenciasInbound" e SET "EvidenciaAnteriorId" = v.anterior
              FROM vinculos v WHERE v.nueva = e."Id";
            """);

        // El bloqueo de fila que toma el veredicto serializa el UPDATE. La consulta del disparador
        // ve la aceptación confirmada durante la espera, incluso si es de solo conclusión o ya no
        // hay una asignación que permita leerla. No se concede una vía de consulta entre Tenants.
        migrationBuilder.Sql("""
            CREATE FUNCTION public.app_inbound_impedir_edicion_original_validado()
            RETURNS trigger LANGUAGE plpgsql VOLATILE SECURITY DEFINER
            SET search_path TO 'pg_catalog', 'pg_temp'
            AS $$
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles
                                WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                    RAISE EXCEPTION 'No se puede comprobar la aceptación del original.' USING ERRCODE = '42501';
                END IF;
                IF pg_catalog.current_setting('transaction_isolation') <> 'read committed' THEN
                    RAISE EXCEPTION 'La edición del Documento original exige READ COMMITTED.' USING ERRCODE = '25000';
                END IF;
                IF EXISTS (
                    SELECT 1 FROM public."EvidenciasInbound" e
                     WHERE e."TenantOrigenId" = OLD."TenantId" AND e."DocumentoOrigenId" = OLD."Id"
                       AND NOT e."EstaEliminado" AND e."Estado" = 'Aceptada'
                ) THEN
                    RAISE EXCEPTION 'No se puede editar un documento ya validado.'
                        USING ERRCODE = '23514', CONSTRAINT = 'CK_Documentos_OriginalValidado';
                END IF;
                RETURN NEW;
            END;
            $$;
            REVOKE ALL ON FUNCTION public.app_inbound_impedir_edicion_original_validado()
                FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;

            CREATE TRIGGER impedir_edicion_original_validado
            BEFORE UPDATE ON public."Documentos"
            FOR EACH ROW WHEN (
                (OLD."FechaEmision", OLD."FechaVencimiento", OLD."EstadoVigencia", OLD."Horas", OLD."Nivel", OLD."EsRenuncia")
                    IS DISTINCT FROM
                (NEW."FechaEmision", NEW."FechaVencimiento", NEW."EstadoVigencia", NEW."Horas", NEW."Nivel", NEW."EsRenuncia")
                OR ((OLD."ArchivoUrl", OLD."Comentarios") IS DISTINCT FROM (NEW."ArchivoUrl", NEW."Comentarios")
                    AND NOT (OLD."AnonimizadoEnUtc" IS NULL AND NEW."AnonimizadoEnUtc" IS NOT NULL
                             AND NEW."ArchivoUrl" IS NULL AND NEW."Comentarios" IS NULL))
            )
            EXECUTE FUNCTION public.app_inbound_impedir_edicion_original_validado();
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DROP TRIGGER impedir_edicion_original_validado ON public."Documentos";
            DROP FUNCTION public.app_inbound_impedir_edicion_original_validado();
            """);
        migrationBuilder.DropIndex("IX_EvidenciasInbound_TenantOrigenId_DocumentoOrigenId", "EvidenciasInbound");
        migrationBuilder.DropColumn("EvidenciaAnteriorId", "EvidenciasInbound");
    }
}
