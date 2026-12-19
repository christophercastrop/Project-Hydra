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
            -- Conserva lo aceptado antes de esta migración. La lectura de hoy no sirve para juzgarlo (una revocación
            -- posterior no invalida una aceptación legítima), pero sí se exige que el original exista y sea del Tenant TEC
            -- que participa en el contrato: una referencia a un tercero no protege nada. Una rechazada con las dos horas
            -- iguales es ambigua (nació rechazada o se rechazó en ese instante): se conserva por prevención y se cuenta.
            UPDATE public."EvidenciasInbound" e SET "TuvoAceptacion" = true
             WHERE (e."Estado" = 'Aceptada' OR e."RechazadaEnUtc" >= e."ValidadaEnUtc")
               AND EXISTS (SELECT 1 FROM public."Documentos" d
                            WHERE d."TenantId" = e."TenantOrigenId" AND d."Id" = e."DocumentoOrigenId")
               AND EXISTS (SELECT 1 FROM public."ContratosAcceso" c
                            WHERE c."TenantId" = e."TenantId" AND c."Id" = e."ContratoAccesoId"
                              AND c."TenantContratistaId" = e."TenantOrigenId");

            DO $procedencia$
            DECLARE
                sin_procedencia bigint;
                por_prevencion bigint;
            BEGIN
                -- Una aceptada viva cuenta para el cumplimiento y el acceso. El alta normal exige el vínculo con el Tenant TEC,
                -- así que una sin él es una escritura ajena al producto: alguien tiene que revisarla antes de seguir.
                SELECT count(*) INTO sin_procedencia FROM public."EvidenciasInbound" e
                 WHERE e."Estado" = 'Aceptada' AND NOT e."EstaEliminado" AND NOT e."TuvoAceptacion"
                   AND EXISTS (SELECT 1 FROM public."Documentos" d
                                WHERE d."TenantId" = e."TenantOrigenId" AND d."Id" = e."DocumentoOrigenId");
                IF sin_procedencia > 0 THEN
                    RAISE EXCEPTION 'Hay % evidencias aceptadas de un original ajeno al Tenant TEC de su contrato.', sin_procedencia
                        USING ERRCODE = '23514', CONSTRAINT = 'CK_Migracion_AceptadasConProcedencia';
                END IF;
                SELECT count(*) INTO por_prevencion FROM public."EvidenciasInbound" e
                 WHERE e."TuvoAceptacion" AND e."Estado" <> 'Aceptada' AND e."RechazadaEnUtc" = e."ValidadaEnUtc";
                RAISE NOTICE 'Histórico Inbound: % evidencias cuyo original se conserva por prevención, de rechazos con la misma hora que su alta.',
                    por_prevencion;
            END
            $procedencia$;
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
                -- Documentos que, siguiendo sus sustituciones, vuelven a sí mismos. Cada uno tiene un solo sucesor, así
                -- que un ciclo no tiene salida: sin sus eslabones, lo que queda es acíclico desde cualquier raíz.
                CREATE TEMP TABLE en_ciclo ON COMMIT DROP AS
                SELECT a."TenantId" AS origen, a."Id" AS documento FROM public."Documentos" a
                 WHERE a."SustituidoPorDocumentoId" IS NOT NULL AND EXISTS (
                       WITH RECURSIVE s AS (
                           SELECT a."SustituidoPorDocumentoId" AS id, ARRAY[a."Id"] AS camino
                           UNION ALL
                           SELECT d."SustituidoPorDocumentoId", s.camino || d."Id"
                             FROM s JOIN public."Documentos" d ON d."TenantId" = a."TenantId" AND d."Id" = s.id
                            WHERE d."SustituidoPorDocumentoId" IS NOT NULL AND NOT d."Id" = ANY(s.camino))
                       SELECT 1 FROM s WHERE s.id = a."Id");
                SELECT count(*) INTO ciclos FROM en_ciclo;
                -- Por profundidad en la cadena, no por la marca de tiempo (puede empatar), para que
                -- cada eslabón herede el enlace del anterior.
                FOR r IN WITH RECURSIVE eslabon AS (
                             SELECT a."TenantId" AS origen, a."Id" AS anterior, a."SustituidoPorDocumentoId" AS nuevo,
                                    a."SustituidoEnUtc" AS corte
                               FROM public."Documentos" a
                              WHERE a."SustituidoPorDocumentoId" IS NOT NULL
                                AND NOT EXISTS (SELECT 1 FROM en_ciclo x WHERE x.origen = a."TenantId" AND x.documento = a."Id")
                         ), cadena AS (
                             SELECT a.*, 0 AS profundidad FROM eslabon a
                              WHERE NOT EXISTS (SELECT 1 FROM eslabon p WHERE p.origen = a.origen AND p.nuevo = a.anterior)
                             UNION ALL
                             SELECT s.*, c.profundidad + 1
                               FROM cadena c JOIN eslabon s ON s.origen = c.origen AND s.anterior = c.nuevo
                         )
                         SELECT origen, anterior, nuevo, corte, max(profundidad) AS profundidad FROM cadena
                          GROUP BY origen, anterior, nuevo, corte
                          ORDER BY max(profundidad), corte, anterior LOOP
                    {{Enlazar("r.origen", "r.anterior", "r.nuevo", "r.corte")}}
                    total_ambiguos := total_ambiguos + ambiguos;
                END LOOP;
                DROP TABLE en_ciclo;
                ambiguos := total_ambiguos;
                SELECT count(*) INTO sin_origen FROM public."EvidenciasInbound" e
                 WHERE NOT e."EstaEliminado" AND NOT e."SoloConclusionAptitud"
                   AND NOT EXISTS (SELECT 1 FROM public."Documentos" d
                                    WHERE d."TenantId" = e."TenantOrigenId" AND d."Id" = e."DocumentoOrigenId");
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
            CREATE FUNCTION public.app_inbound_exigir_origen_evidencia(
                p_tenant uuid, p_contrato uuid, p_origen uuid, p_documento uuid)
            RETURNS void LANGUAGE plpgsql VOLATILE SECURITY DEFINER
            SET search_path TO 'pg_catalog', 'pg_temp'
            AS $$
            DECLARE
                legible boolean;
            BEGIN
                -- Una aceptación cuenta para el cumplimiento y el acceso y protege el original: solo existe sobre un
                -- original que el contrato deja leer en ese instante, con o sin usuario firmado. Con otra instantánea
                -- se vería un consentimiento ya revocado.
                IF pg_catalog.current_setting('transaction_isolation') <> 'read committed' THEN
                    RAISE EXCEPTION 'La aceptación de una evidencia exige READ COMMITTED.' USING ERRCODE = '25000';
                END IF;
                -- Dos vueltas: la primera decide si se puede mirar el documento antes de bloquearlo; la segunda, con la fila
                -- bloqueada, ve lo confirmado en la espera. Un solo rechazo: no dice si se sustituyó, se revocó o no existe.
                FOR vuelta IN 1..2 LOOP
                    legible := public.app_ctx_tenant_id() IS NOT DISTINCT FROM p_tenant
                        AND EXISTS (
                            SELECT 1 FROM public.app_inbound_lectura_del_contrato(
                                p_tenant, p_contrato, (pg_catalog.clock_timestamp() AT TIME ZONE 'Europe/Madrid')::date) l
                             WHERE l.tenant_contratista = p_origen
                               AND p_documento IN (SELECT public.app_inbound_documentos_del_contrato(
                                   l.tenant_contratista, p_tenant, p_contrato, l.centro_id)));
                    IF legible IS NOT TRUE THEN
                        RAISE EXCEPTION 'El documento de origen no está disponible para este contrato.'
                            USING ERRCODE = '42501', CONSTRAINT = 'CK_EvidenciasInbound_OrigenNoDisponible';
                    END IF;
                    IF vuelta = 1 THEN
                        PERFORM 1 FROM public."Documentos" o
                         WHERE o."TenantId" = p_origen AND o."Id" = p_documento FOR SHARE;
                    END IF;
                END LOOP;
            END;
            $$;
            REVOKE ALL ON FUNCTION public.app_inbound_exigir_origen_evidencia(uuid, uuid, uuid, uuid)
                FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;

            CREATE FUNCTION public.app_inbound_enlazar_evidencia()
            RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER
            SET search_path TO 'pg_catalog', 'pg_temp'
            AS $$
            DECLARE
                administrativa boolean;
            BEGIN
                -- Solo una sesión que ya evita la RLS (migraciones y bootstrap) escribe sin procedencia: no gana nada que
                -- no tuviera. Se mira la sesión y no la ausencia de contexto firmado; current_user es aquí el definidor.
                administrativa := pg_catalog.current_setting('role') = 'none' AND EXISTS (
                    SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = session_user AND (rolsuper OR rolbypassrls));
                IF TG_OP = 'UPDATE' THEN
                    NEW."EvidenciaAnteriorId" := OLD."EvidenciaAnteriorId";
                    -- Toda entrada en aceptada, también la de una fila de baja (su TuvoAceptacion impide purgar el
                    -- original), y la reactivación de una aceptada exigen lo mismo que el alta aceptada.
                    IF NEW."Estado" = 'Aceptada' AND NOT administrativa
                       AND (OLD."Estado" IS DISTINCT FROM 'Aceptada' OR OLD."EstaEliminado" AND NOT NEW."EstaEliminado") THEN
                        PERFORM public.app_inbound_exigir_origen_evidencia(NEW."TenantId", NEW."ContratoAccesoId",
                            NEW."TenantOrigenId", NEW."DocumentoOrigenId");
                    END IF;
                    -- Una aceptada anterior a esta migración sin original acreditado no gana la marca por otro cambio.
                    NEW."TuvoAceptacion" := OLD."TuvoAceptacion" OR NEW."Estado" = 'Aceptada'
                        AND (OLD."Estado" IS DISTINCT FROM 'Aceptada' OR OLD."EstaEliminado" AND NOT NEW."EstaEliminado");
                    RETURN NEW;
                END IF;
                NEW."EvidenciaAnteriorId" := NULL;
                -- Una rechazada no protege nada: queda exenta hasta que se acepte, y entonces se exige arriba.
                IF NEW."Estado" = 'Aceptada' AND NOT administrativa THEN
                    PERFORM public.app_inbound_exigir_origen_evidencia(NEW."TenantId", NEW."ContratoAccesoId",
                        NEW."TenantOrigenId", NEW."DocumentoOrigenId");
                END IF;
                NEW."TuvoAceptacion" := NEW."Estado" = 'Aceptada';
                IF NOT COALESCE(public.app_ctx_valido(), false) THEN
                    RETURN NEW;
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
            DROP FUNCTION public.app_inbound_exigir_origen_evidencia(uuid, uuid, uuid, uuid);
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
