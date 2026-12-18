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

        // La versión nace antes de que exista su evidencia. Guardar sus enlaces en privado evita
        // exponer al Tenant TEC los contratos, tipos o identificadores de evidencia de otros Tenants.
        migrationBuilder.Sql("""
            CREATE TABLE public."EnlacesVersionInbound" (
                origen uuid NOT NULL, documento uuid NOT NULL, tenant uuid NOT NULL,
                contrato uuid NOT NULL, tipo uuid NOT NULL, anterior uuid NOT NULL,
                PRIMARY KEY (origen, documento, tenant, contrato, tipo),
                FOREIGN KEY (origen, documento) REFERENCES public."Documentos" ("TenantId", "Id") ON DELETE CASCADE
            );
            REVOKE ALL ON public."EnlacesVersionInbound"
                FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
            ALTER TABLE public."EnlacesVersionInbound" ENABLE ROW LEVEL SECURITY;
            ALTER TABLE public."EnlacesVersionInbound" FORCE ROW LEVEL SECURITY;

            ALTER TABLE public."EvidenciasInbound" ADD COLUMN "TuvoAceptacion" boolean NOT NULL DEFAULT false;
            UPDATE public."EvidenciasInbound" SET "TuvoAceptacion" =
                "Estado" = 'Aceptada' OR coalesce("RechazadaEnUtc" > "ValidadaEnUtc", false);
            """);

        // Decisión del 2026-12-18: solo la sustitución explícita (SustituirPor, al renovar) enlaza
        // el documento nuevo con el original. Un alta independiente nunca releva a otra evidencia.
        // El disparador corre al marcar el original como sustituido: esa fila queda bloqueada y,
        // en READ COMMITTED, la consulta ve una aceptación confirmada mientras se esperaba.
        migrationBuilder.Sql($$"""
            CREATE FUNCTION public.app_inbound_enlazar_version()
            RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER
            SET search_path TO 'pg_catalog', 'pg_temp'
            AS $$
            DECLARE
                ambiguos bigint;
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles
                                WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                    RAISE EXCEPTION 'No se puede comprobar la cadena documental.' USING ERRCODE = '42501';
                END IF;
                {{Enlazar("NEW.\"TenantId\"", "NEW.\"Id\"", "NEW.\"SustituidoPorDocumentoId\"", "'infinity'::timestamptz")}}
                RETURN NEW;
            END;
            $$;
            REVOKE ALL ON FUNCTION public.app_inbound_enlazar_version()
                FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
            CREATE TRIGGER enlazar_version AFTER UPDATE OF "SustituidoPorDocumentoId" ON public."Documentos"
                FOR EACH ROW WHEN (OLD."SustituidoPorDocumentoId" IS NULL AND NEW."SustituidoPorDocumentoId" IS NOT NULL)
                EXECUTE FUNCTION public.app_inbound_enlazar_version();

            DO $historial$
            DECLARE
                r record;
                ambiguos bigint;
                total_ambiguos bigint := 0;
                sin_origen bigint;
                ciclos bigint;
            BEGIN
                -- Por profundidad en la cadena, no por la marca de tiempo (puede empatar), para que
                -- cada eslabón herede el enlace del anterior.
                FOR r IN WITH RECURSIVE cadena AS (
                             SELECT a."TenantId" AS origen, a."Id" AS anterior, a."SustituidoPorDocumentoId" AS nuevo,
                                    a."SustituidoEnUtc" AS corte, 0 AS profundidad, ARRAY[a."Id"] AS camino
                               FROM public."Documentos" a
                              WHERE a."SustituidoPorDocumentoId" IS NOT NULL
                                AND NOT EXISTS (SELECT 1 FROM public."Documentos" p
                                                 WHERE p."TenantId" = a."TenantId" AND p."SustituidoPorDocumentoId" = a."Id")
                             UNION ALL
                             SELECT s."TenantId", s."Id", s."SustituidoPorDocumentoId", s."SustituidoEnUtc", c.profundidad + 1,
                                    c.camino || s."Id"
                               FROM cadena c
                               JOIN public."Documentos" s ON s."TenantId" = c.origen AND s."Id" = c.nuevo
                              WHERE s."SustituidoPorDocumentoId" IS NOT NULL
                                AND NOT s."Id" = ANY(c.camino)
                         )
                         -- Una cadena malformada que vuelve sobre sí misma (A→B→C→B) se corta antes del eslabón
                         -- que cierra el ciclo: ni se recorre dos veces ni se enlazan evidencias en círculo.
                         SELECT origen, anterior, nuevo, corte FROM cadena WHERE NOT nuevo = ANY(camino)
                          ORDER BY profundidad, corte, anterior LOOP
                    {{Enlazar("r.origen", "r.anterior", "r.nuevo", "r.corte")}}
                    total_ambiguos := total_ambiguos + ambiguos;
                END LOOP;
                ambiguos := total_ambiguos;
                SELECT count(*) INTO sin_origen FROM public."EvidenciasInbound" e
                 WHERE NOT e."EstaEliminado" AND NOT e."SoloConclusionAptitud"
                   AND NOT EXISTS (SELECT 1 FROM public."Documentos" d
                                    WHERE d."TenantId" = e."TenantOrigenId" AND d."Id" = e."DocumentoOrigenId");
                SELECT count(*) INTO ciclos FROM public."Documentos" a
                 WHERE a."SustituidoPorDocumentoId" IS NOT NULL AND EXISTS (
                       WITH RECURSIVE s AS (
                           SELECT a."SustituidoPorDocumentoId" AS id, ARRAY[a."Id"] AS camino
                           UNION ALL
                           SELECT d."SustituidoPorDocumentoId", s.camino || d."Id"
                             FROM s JOIN public."Documentos" d ON d."TenantId" = a."TenantId" AND d."Id" = s.id
                            WHERE d."SustituidoPorDocumentoId" IS NOT NULL AND NOT d."Id" = ANY(s.camino))
                       SELECT 1 FROM s WHERE s.id = a."Id");
                RAISE NOTICE 'Histórico Inbound omitido: % enlaces ambiguos, % evidencias sin original, % documentos en una cadena circular.',
                    ambiguos, sin_origen, ciclos;
            END
            $historial$;

            UPDATE public."EvidenciasInbound" e SET "EvidenciaAnteriorId" = v.anterior
              FROM public."EnlacesVersionInbound" v
             WHERE v.origen = e."TenantOrigenId" AND v.documento = e."DocumentoOrigenId"
               AND v.tenant = e."TenantId" AND v.contrato = e."ContratoAccesoId" AND v.tipo = e."TipoDocumentoId"
               AND NOT e."SoloConclusionAptitud" AND NOT e."EstaEliminado"
               AND EXISTS (SELECT 1 FROM public."Documentos" d
                            WHERE d."TenantId" = v.origen AND d."Id" = v.documento
                              AND d."TrabajadorId" IS NOT DISTINCT FROM e."TrabajadorOrigenId");
            """);

        // El alta de la evidencia solo copia la decisión de la subida. Tampoco azul puede
        // aportar un enlace ni alterar el historial al cambiar el estado de la evidencia.
        migrationBuilder.Sql("""
            CREATE FUNCTION public.app_inbound_procedencia_acreditada(
                p_tenant uuid, p_contrato uuid, p_origen uuid, p_documento uuid)
            RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER
            SET search_path TO 'pg_catalog', 'pg_temp'
            AS $$
            BEGIN
                -- Serializa con la sustitución del original en los dos órdenes: si la renovación
                -- ganó, la consulta siguiente ya ve el original sustituido.
                PERFORM 1 FROM public."Documentos" o
                 WHERE o."TenantId" = p_origen AND o."Id" = p_documento FOR SHARE;
                IF EXISTS (SELECT 1 FROM public."Documentos" o
                            WHERE o."TenantId" = p_origen AND o."Id" = p_documento
                              AND o."SustituidoPorDocumentoId" IS NOT NULL) THEN
                    RAISE EXCEPTION 'El documento ya se ha sustituido por una versión nueva.'
                        USING ERRCODE = '23514', CONSTRAINT = 'CK_EvidenciasInbound_OrigenSustituido';
                END IF;
                -- Solo una aceptación sobre un original que el contrato deja leer en ese instante puede proteger
                -- después el original: una fila fabricada o ilegible se guarda, pero nunca bloquea nada.
                RETURN public.app_ctx_tenant_id() IS NOT DISTINCT FROM p_tenant
                   AND EXISTS (
                        SELECT 1 FROM public.app_inbound_lectura_del_contrato(
                            p_tenant, p_contrato, (pg_catalog.clock_timestamp() AT TIME ZONE 'Europe/Madrid')::date) l
                         WHERE l.tenant_contratista = p_origen
                           AND p_documento IN (SELECT public.app_inbound_documentos_del_contrato(
                               l.tenant_contratista, p_tenant, p_contrato, l.centro_id)));
            END;
            $$;
            REVOKE ALL ON FUNCTION public.app_inbound_procedencia_acreditada(uuid, uuid, uuid, uuid)
                FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;

            CREATE FUNCTION public.app_inbound_enlazar_evidencia()
            RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER
            SET search_path TO 'pg_catalog', 'pg_temp'
            AS $$
            DECLARE
                acreditada boolean;
            BEGIN
                -- TuvoAceptacion: hubo una aceptación con procedencia acreditada al aceptar. Queda fijada aunque la
                -- lectura caduque después; solo una entrada en aceptada (también de baja) o la reactivación de una
                -- aceptada la evalúan, y nunca se puede escribir a mano. Sin contexto firmado escribe una identidad
                -- propietaria (siembras y migraciones), de confianza.
                IF TG_OP = 'UPDATE' THEN
                    NEW."EvidenciaAnteriorId" := OLD."EvidenciaAnteriorId";
                    NEW."TuvoAceptacion" := OLD."TuvoAceptacion";
                    IF NEW."Estado" = 'Aceptada'
                       AND (OLD."Estado" IS DISTINCT FROM 'Aceptada' OR OLD."EstaEliminado" AND NOT NEW."EstaEliminado") THEN
                        -- IF y no OR: el orden de evaluación de una expresión no está garantizado.
                        IF COALESCE(public.app_ctx_valido(), false) THEN
                            acreditada := public.app_inbound_procedencia_acreditada(NEW."TenantId", NEW."ContratoAccesoId",
                                NEW."TenantOrigenId", NEW."DocumentoOrigenId");
                        ELSE
                            acreditada := true;
                        END IF;
                        NEW."TuvoAceptacion" := OLD."TuvoAceptacion" OR acreditada;
                    END IF;
                    RETURN NEW;
                END IF;
                NEW."EvidenciaAnteriorId" := NULL;
                IF NOT COALESCE(public.app_ctx_valido(), false) THEN
                    NEW."TuvoAceptacion" := NEW."Estado" = 'Aceptada';
                    RETURN NEW;
                END IF;
                NEW."TuvoAceptacion" := false;
                IF NEW."Estado" = 'Aceptada' THEN
                    NEW."TuvoAceptacion" := public.app_inbound_procedencia_acreditada(NEW."TenantId", NEW."ContratoAccesoId",
                        NEW."TenantOrigenId", NEW."DocumentoOrigenId");
                END IF;
                IF NEW."EstaEliminado" THEN
                    RETURN NEW;
                END IF;
                IF NEW."SoloConclusionAptitud" THEN
                    RETURN NEW;
                END IF;
                SELECT v.anterior INTO NEW."EvidenciaAnteriorId"
                  FROM public."EnlacesVersionInbound" v
                  JOIN public."Documentos" d ON d."TenantId" = v.origen AND d."Id" = v.documento
                 WHERE v.origen = NEW."TenantOrigenId" AND v.documento = NEW."DocumentoOrigenId"
                   AND v.tenant = NEW."TenantId" AND v.contrato = NEW."ContratoAccesoId" AND v.tipo = NEW."TipoDocumentoId"
                   AND d."TrabajadorId" IS NOT DISTINCT FROM NEW."TrabajadorOrigenId"
                   AND NOT d."EstaEliminado" AND d."AnonimizadoEnUtc" IS NULL
                   AND EXISTS (
                        SELECT 1 FROM public.app_inbound_lectura_del_contrato(
                            NEW."TenantId", NEW."ContratoAccesoId", (pg_catalog.clock_timestamp() AT TIME ZONE 'Europe/Madrid')::date) l
                         WHERE l.tenant_contratista = NEW."TenantOrigenId"
                           AND NEW."DocumentoOrigenId" IN (SELECT public.app_inbound_documentos_del_contrato(
                               l.tenant_contratista, NEW."TenantId", NEW."ContratoAccesoId", l.centro_id)));
                RETURN NEW;
            END;
            $$;
            REVOKE ALL ON FUNCTION public.app_inbound_enlazar_evidencia()
                FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
            CREATE TRIGGER enlazar_evidencia_anterior BEFORE INSERT OR UPDATE OF "Estado", "EstaEliminado", "EvidenciaAnteriorId", "TuvoAceptacion"
                ON public."EvidenciasInbound" FOR EACH ROW EXECUTE FUNCTION public.app_inbound_enlazar_evidencia();
            """);

        migrationBuilder.Sql(VeredictosConEnlace());

        // La baja lógica no toca la copia ni el enlace. Solo verde solicita el cotejo de las
        // condiciones porque sabe compensar el PDF firmado. Ambas ranuras protegen la baja física.
        migrationBuilder.Sql("""
            CREATE FUNCTION public.app_inbound_impedir_edicion_original_validado()
            RETURNS trigger LANGUAGE plpgsql VOLATILE SECURITY DEFINER
            SET search_path TO 'pg_catalog', 'pg_temp'
            AS $$
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles
                                WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                    RAISE EXCEPTION 'No se puede comprobar la cadena documental.' USING ERRCODE = '42501';
                END IF;
                IF pg_catalog.current_setting('transaction_isolation') <> 'read committed' THEN
                    RAISE EXCEPTION 'El cotejo del original exige READ COMMITTED.' USING ERRCODE = '25000';
                END IF;
                IF EXISTS (SELECT 1 FROM public."EvidenciasInbound" e
                            WHERE e."TenantOrigenId" = OLD."TenantId" AND e."DocumentoOrigenId" = OLD."Id"
                              AND CASE WHEN TG_OP = 'DELETE' THEN e."TuvoAceptacion"
                                       ELSE e."Estado" = 'Aceptada' AND NOT e."EstaEliminado" AND e."TuvoAceptacion" END) THEN
                    RAISE EXCEPTION 'Este documento se está usando en un requerimiento.'
                        USING ERRCODE = '23514', CONSTRAINT = 'CK_Documentos_OriginalValidado';
                END IF;
                IF TG_OP = 'DELETE' THEN RETURN OLD; END IF;
                RETURN NEW;
            END;
            $$;
            REVOKE ALL ON FUNCTION public.app_inbound_impedir_edicion_original_validado()
                FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
            CREATE TRIGGER impedir_borrado_original_validado BEFORE DELETE ON public."Documentos"
                FOR EACH ROW EXECUTE FUNCTION public.app_inbound_impedir_edicion_original_validado();
            CREATE TRIGGER impedir_edicion_original_validado
            BEFORE UPDATE OF "ComprobarCondicionesInbound" ON public."Documentos"
            FOR EACH ROW WHEN (
                (OLD."FechaEmision", OLD."FechaVencimiento", OLD."EstadoVigencia") IS DISTINCT FROM
                (NEW."FechaEmision", NEW."FechaVencimiento", NEW."EstadoVigencia")
                OR (OLD."ArchivoUrl" IS DISTINCT FROM NEW."ArchivoUrl"
                    AND NOT (OLD."AnonimizadoEnUtc" IS NULL AND NEW."AnonimizadoEnUtc" IS NOT NULL
                             AND NEW."ArchivoUrl" IS NULL AND NEW."Comentarios" IS NULL))
            )
            EXECUTE FUNCTION public.app_inbound_impedir_edicion_original_validado();
            """);
    }

    // Enlaza el sustituto con la aceptación del original sustituido en ese instante, por Tenant
    // TCE, contrato y tipo adjudicado. Si el original no tenía aceptación para esa clave, el
    // sustituto hereda el enlace del original (una sustituta pendiente o rechazada que se vuelve a
    // sustituir conserva el original aceptado). Deja en «ambiguos» las claves que el historial no
    // permite ordenar. Los tipos de salud y de solo conclusión nunca se enlazan.
    private static string Enlazar(string origen, string anterior, string nuevo, string corte) => $$"""
        WITH sustituto AS (
            SELECT n."TenantId", n."Id" FROM public."Documentos" n
              JOIN public."TiposDocumento" t ON t."TenantId" = n."TenantId" AND t."Id" = n."TipoDocumentoId"
             WHERE n."TenantId" = {{origen}} AND n."Id" = {{nuevo}} AND n."AnonimizadoEnUtc" IS NULL
               AND (n."TrabajadorId" IS NOT NULL OR n."EmpresaId" IS NOT NULL)
               AND NOT t."SoloConclusionAptitud" AND t."Sensibilidad" <> 'CategoriaEspecialSalud'
        ), candidatos AS (
            SELECT e."TenantId" AS tenant, e."ContratoAccesoId" AS contrato, e."TipoDocumentoId" AS tipo,
                   e."Id" AS anterior, e."ValidadaEnUtc" = {{corte}} AS simultanea,
                   rank() OVER (PARTITION BY e."TenantId", e."ContratoAccesoId", e."TipoDocumentoId"
                                ORDER BY e."ValidadaEnUtc" DESC, e."EsRevalidacionPorCorte" DESC) AS puesto
              FROM public."EvidenciasInbound" e
              JOIN public."TiposDocumento" x ON x."TenantId" = e."TenantId" AND x."Id" = e."TipoDocumentoId"
             WHERE EXISTS (SELECT 1 FROM sustituto)
               AND e."TenantOrigenId" = {{origen}} AND e."DocumentoOrigenId" = {{anterior}}
               AND NOT e."EstaEliminado" AND NOT e."SoloConclusionAptitud"
               AND NOT x."SoloConclusionAptitud" AND x."Sensibilidad" <> 'CategoriaEspecialSalud'
               AND e."ValidadaEnUtc" <= {{corte}}
               AND (e."Estado" = 'Aceptada' OR e."RechazadaEnUtc" > {{corte}})
        ), elecciones AS (
            SELECT tenant, contrato, tipo,
                   CASE WHEN count(*) = 1 AND NOT bool_or(simultanea) THEN (array_agg(anterior))[1] END AS anterior
              FROM candidatos WHERE puesto = 1
             GROUP BY tenant, contrato, tipo
        ), directos AS (
            INSERT INTO public."EnlacesVersionInbound" (origen, documento, tenant, contrato, tipo, anterior)
            SELECT {{origen}}, {{nuevo}}, tenant, contrato, tipo, anterior FROM elecciones WHERE anterior IS NOT NULL
            ON CONFLICT DO NOTHING
        ), heredados AS (
            INSERT INTO public."EnlacesVersionInbound" (origen, documento, tenant, contrato, tipo, anterior)
            SELECT v.origen, {{nuevo}}, v.tenant, v.contrato, v.tipo, v.anterior
              FROM public."EnlacesVersionInbound" v
             WHERE EXISTS (SELECT 1 FROM sustituto)
               AND v.origen = {{origen}} AND v.documento = {{anterior}}
               AND NOT EXISTS (SELECT 1 FROM elecciones el
                                WHERE el.tenant = v.tenant AND el.contrato = v.contrato AND el.tipo = v.tipo)
            ON CONFLICT DO NOTHING
        )
        SELECT count(*) INTO ambiguos FROM elecciones WHERE anterior IS NULL;
        """;

    // Proyectar el enlace persistido únicamente entre dos filas que ya devuelve la función.
    // No exponer los identificadores de evidencia del Tenant TCE ni ampliar los permisos de azul.
    private static string VeredictosConEnlace()
    {
        var sql = new VeredictosTecPorNivel().UpOperations.OfType<SqlOperation>().Single().Sql
            .Replace("app_inbound_tec_veredictos_v2", "app_inbound_tec_veredictos_v3", StringComparison.Ordinal);
        sql = UnaSolaVez(sql, "\"Revisiones\" text)", """
            "Revisiones" text, "DocumentoAnteriorId" uuid, "TipoPropioBajaId" uuid,
            "TrabajadorBajaId" uuid, "EmpresaBajaId" uuid, "CreadoBajaEnUtc" timestamptz)
            """);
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
                   d.vencimiento, d.tolerancia, d.revisiones, p.documento,
                   b."TipoDocumentoId", b."TrabajadorId", b."EmpresaId", b."CreadoEnUtc"
              FROM dictamenes d LEFT JOIN dictamenes p
                ON p.evidencia = d.anterior AND p.tenant = d.tenant AND p.contrato = d.contrato
               AND p.tipo = d.tipo AND p.trabajador IS NOT DISTINCT FROM d.trabajador
              LEFT JOIN public."Documentos" b
                ON b."TenantId" = v_tec AND b."Id" = d.documento AND b."EstaEliminado"
               AND b."AnonimizadoEnUtc" IS NULL AND d.emision IS NOT NULL
               AND (d.estado = 'Aceptada' OR p.documento IS NOT NULL)
               AND b."TrabajadorId" IS NOT DISTINCT FROM d.trabajador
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
            DROP TRIGGER impedir_borrado_original_validado ON public."Documentos";
            DROP TRIGGER impedir_edicion_original_validado ON public."Documentos";
            DROP FUNCTION public.app_inbound_impedir_edicion_original_validado();
            DROP TRIGGER enlazar_evidencia_anterior ON public."EvidenciasInbound";
            DROP FUNCTION public.app_inbound_enlazar_evidencia();
            DROP FUNCTION public.app_inbound_procedencia_acreditada(uuid, uuid, uuid, uuid);
            DROP TRIGGER enlazar_version ON public."Documentos";
            DROP FUNCTION public.app_inbound_enlazar_version();
            DROP TABLE public."EnlacesVersionInbound";
            ALTER TABLE public."EvidenciasInbound" DROP COLUMN "TuvoAceptacion";
            """);
        migrationBuilder.DropColumn("ComprobarCondicionesInbound", "Documentos");
        migrationBuilder.DropIndex("IX_EvidenciasInbound_TenantOrigenId_DocumentoOrigenId", "EvidenciasInbound");
        migrationBuilder.DropColumn("EvidenciaAnteriorId", "EvidenciasInbound");
    }
}
