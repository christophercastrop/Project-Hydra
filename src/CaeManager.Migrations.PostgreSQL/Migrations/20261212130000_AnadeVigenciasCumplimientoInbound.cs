using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    public partial class AnadeVigenciasCumplimientoInbound : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Una sola frontera entre la foto inicial y las escrituras que ya publican aviso, antes de cualquier otro bloqueo.
            // CambiosCumplimientoInbound va primero porque el recálculo de un estado existente la escribe antes que
            // EstadosCumplimientoInbound. Con un estado nuevo el orden es el contrario y ningún orden fijo cubre los dos:
            // si coinciden, PostgreSQL anula una de las dos transacciones entera (40P01) y se repite el aviso o la migración.
            migrationBuilder.Sql("""
                LOCK TABLE public."CambiosCumplimientoInbound" IN ACCESS EXCLUSIVE MODE;
                LOCK TABLE public."ContratosAcceso", public."ParticipacionesContratoAcceso",
                    public."EstadosCumplimientoInbound" IN SHARE ROW EXCLUSIVE MODE;
                """);

            migrationBuilder.CreateTable(
                name: "VigenciasCumplimientoInbound",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ContratoAccesoId = table.Column<Guid>(type: "uuid", nullable: false),
                    Revision = table.Column<int>(type: "integer", nullable: false),
                    FechaEfecto = table.Column<DateOnly>(type: "date", nullable: false),
                    FechaFin = table.Column<DateOnly>(type: "date", nullable: true),
                    InicioCobertura = table.Column<DateOnly>(type: "date", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_VigenciasCumplimientoInbound", x => x.Id);
                    table.ForeignKey("FK_VigenciasCumplimientoInbound_Contrato", x => new { x.TenantId, x.ContratoAccesoId },
                        "ContratosAcceso", new[] { "TenantId", "Id" }, onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex("UX_VigenciasCumplimientoInbound_Revision", "VigenciasCumplimientoInbound",
                new[] { "TenantId", "ContratoAccesoId", "Revision" }, unique: true);

            migrationBuilder.AddColumn<bool>("FechadoAlProcesar", "CambiosCumplimientoInbound",
                type: "boolean", nullable: false, defaultValue: false);

            migrationBuilder.Sql("""
                ALTER TABLE public."VigenciasCumplimientoInbound" ENABLE ROW LEVEL SECURITY;
                ALTER TABLE ONLY public."VigenciasCumplimientoInbound" FORCE ROW LEVEL SECURITY;
                CREATE POLICY aislamiento_tenant ON public."VigenciasCumplimientoInbound"
                    USING ("TenantId" = (SELECT public.app_ctx_tenant_id()))
                    WITH CHECK ("TenantId" = (SELECT public.app_ctx_tenant_id()));
                REVOKE ALL ON TABLE public."VigenciasCumplimientoInbound" FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
                GRANT SELECT, INSERT ON TABLE public."VigenciasCumplimientoInbound" TO cae_app_runtime;

                CREATE FUNCTION public.vigencia_inbound_solo_insercion() RETURNS trigger
                LANGUAGE plpgsql SET search_path TO 'pg_catalog', 'pg_temp' AS $$
                BEGIN
                    IF TG_OP = 'DELETE' AND EXISTS (
                        SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = current_user AND rolsuper) THEN
                        RETURN OLD;
                    END IF;
                    RAISE EXCEPTION 'VigenciasCumplimientoInbound es de solo inserción' USING ERRCODE = '42501';
                END
                $$;
                REVOKE ALL ON FUNCTION public.vigencia_inbound_solo_insercion() FROM PUBLIC;
                CREATE TRIGGER vigencia_inbound_solo_insercion
                    BEFORE UPDATE OR DELETE ON public."VigenciasCumplimientoInbound"
                    FOR EACH ROW EXECUTE FUNCTION public.vigencia_inbound_solo_insercion();

                DO $relleno$
                BEGIN
                    IF pg_catalog.row_security_active('public."ContratosAcceso"'::regclass)
                        OR pg_catalog.row_security_active('public."ParticipacionesContratoAcceso"'::regclass)
                        OR pg_catalog.row_security_active('public."EstadosCumplimientoInbound"'::regclass)
                        OR pg_catalog.row_security_active('public."CambiosCumplimientoInbound"'::regclass)
                        OR pg_catalog.row_security_active('public."VigenciasCumplimientoInbound"'::regclass) THEN
                        RAISE EXCEPTION 'El migrador no ve todos los contratos de acceso de los Tenants TCE.' USING ERRCODE = '42501';
                    END IF;
                END
                $relleno$;
                INSERT INTO public."VigenciasCumplimientoInbound"
                    ("Id", "TenantId", "ContratoAccesoId", "Revision", "FechaEfecto", "FechaFin", "InicioCobertura")
                SELECT uuidv7(), "TenantId", "Id", 1,
                    LEAST("FechaInicio", (statement_timestamp() AT TIME ZONE 'Europe/Madrid')::date), "FechaFin", "FechaInicio"
                FROM public."ContratosAcceso";

                -- Antes del relevo el cierre era inclusivo y la retirada excluía su propio día.
                -- Se conserva la primera fecha sin derecho y se neutraliza también cada valor
                -- posterior a una baja retroactiva, sin alterar las observaciones originales.
                WITH limites AS (
                    SELECT e."TenantId", e."Id", e."Revision",
                        LEAST(c."FechaCierreReal" + 1, p."FechaRetirada") AS baja
                    FROM public."EstadosCumplimientoInbound" e
                    JOIN public."ContratosAcceso" c ON (c."TenantId", c."Id") = (e."TenantId", e."ContratoAccesoId")
                    JOIN public."ParticipacionesContratoAcceso" p ON (p."TenantId", p."Id") = (e."TenantId", e."ParticipacionId")
                    WHERE NOT e."SoloEstadoActual"
                ), ultimos AS (
                    SELECT DISTINCT ON (l."TenantId", l."Id", GREATEST(l.baja, h."FechaEfecto"))
                        l."TenantId", l."Id", l."Revision", GREATEST(l.baja, h."FechaEfecto") AS fecha,
                        h."Id" IS NULL OR h."Estado" IS NOT NULL AS falta_baja
                    FROM limites l
                    LEFT JOIN public."CambiosCumplimientoInbound" h
                        ON (h."TenantId", h."EstadoCumplimientoId") = (l."TenantId", l."Id")
                    WHERE l.baja <= (statement_timestamp() AT TIME ZONE 'Europe/Madrid')::date
                    ORDER BY l."TenantId", l."Id", GREATEST(l.baja, h."FechaEfecto"), h."FechaEfecto" DESC, h."Revision" DESC
                ), bajas AS (
                    INSERT INTO public."CambiosCumplimientoInbound"
                        ("Id", "TenantId", "EstadoCumplimientoId", "Revision", "FechaEfecto")
                    SELECT uuidv7(), "TenantId", "Id",
                        "Revision" + row_number() OVER (PARTITION BY "TenantId", "Id" ORDER BY fecha), fecha
                    FROM ultimos WHERE falta_baja
                    RETURNING "TenantId", "EstadoCumplimientoId", "Revision"
                )
                UPDATE public."EstadosCumplimientoInbound" e
                SET "Estado" = NULL, "Causa" = NULL, "Vencimiento" = NULL, "Revision" = b.revision
                FROM (SELECT "TenantId", "EstadoCumplimientoId", max("Revision") AS revision
                      FROM bajas GROUP BY "TenantId", "EstadoCumplimientoId") b
                WHERE (e."TenantId", e."Id") = (b."TenantId", b."EstadoCumplimientoId");

                -- También cubre altas de los sembradores y escrituras de la ranura anterior.
                CREATE FUNCTION public.avisar_vigencia_inbound() RETURNS trigger
                LANGUAGE plpgsql SET search_path TO 'pg_catalog', 'pg_temp' AS $$
                DECLARE
                    aviso uuid := uuidv7();
                BEGIN
                    IF TG_OP = 'UPDATE' AND NEW."FechaFin" IS NOT DISTINCT FROM OLD."FechaFin" THEN
                        RETURN NEW;
                    END IF;
                    INSERT INTO public."EventosBandejaSalida"
                        ("Id", "TenantId", "AgregadoId", "Tipo", "VersionEsquema", "Payload", "ClaveIdempotencia",
                         "OcurridoEnUtc", "Estado", "Intentos", "SiguienteIntentoEnUtc")
                    VALUES (aviso, NEW."TenantId", NEW."Id", 'Inbound.VigenciaContratoAcceso', 1,
                        jsonb_build_object('ContratoAccesoId', NEW."Id"), 'vigencia:' || aviso,
                        clock_timestamp(), 0, 0, '-infinity');
                    RETURN NEW;
                END
                $$;
                REVOKE ALL ON FUNCTION public.avisar_vigencia_inbound() FROM PUBLIC;
                CREATE TRIGGER avisar_vigencia_inbound AFTER INSERT OR UPDATE OF "FechaFin" ON public."ContratosAcceso"
                    FOR EACH ROW EXECUTE FUNCTION public.avisar_vigencia_inbound();

                -- La retirada es irreversible. También la ranura anterior publica el recálculo
                -- en la transacción que la confirma, una sola vez por Participación.
                CREATE FUNCTION public.avisar_retirada_participacion_inbound() RETURNS trigger
                LANGUAGE plpgsql SET search_path TO 'pg_catalog', 'pg_temp' AS $$
                BEGIN
                    INSERT INTO public."EventosBandejaSalida"
                        ("Id", "TenantId", "AgregadoId", "Tipo", "VersionEsquema", "Payload", "ClaveIdempotencia",
                         "OcurridoEnUtc", "Estado", "Intentos", "SiguienteIntentoEnUtc")
                    VALUES (uuidv7(), NEW."TenantId", NEW."ContratoAccesoId", 'Inbound.RecalcularCumplimiento', 1,
                        jsonb_build_object('ContratoAccesoId', NEW."ContratoAccesoId"), 'retirada:' || NEW."Id",
                        clock_timestamp(), 0, 0, '-infinity');
                    RETURN NEW;
                END
                $$;
                REVOKE ALL ON FUNCTION public.avisar_retirada_participacion_inbound() FROM PUBLIC;
                CREATE TRIGGER avisar_retirada_participacion_inbound AFTER UPDATE OF "FechaRetirada" ON public."ParticipacionesContratoAcceso"
                    FOR EACH ROW WHEN (OLD."FechaRetirada" IS NULL AND NEW."FechaRetirada" IS NOT NULL)
                    EXECUTE FUNCTION public.avisar_retirada_participacion_inbound();

                -- La ranura anterior despacha tipos desconocidos sin ejecutar el suscriptor.
                CREATE FUNCTION public.conservar_aviso_vigencia_inbound() RETURNS trigger
                LANGUAGE plpgsql SET search_path TO 'pg_catalog', 'pg_temp' AS $$
                BEGIN
                    IF NOT EXISTS (SELECT 1 FROM public."ProcesamientosEventoBandejaSalida"
                        WHERE "TenantId" = NEW."TenantId" AND "EventoId" = NEW."Id" AND "Suscriptor" = 'Inbound.EstadoCumplimiento') THEN
                        NEW."Estado" := 0;
                        NEW."SiguienteIntentoEnUtc" := NEW."DespachadoEnUtc" + interval '2 minutes';
                        NEW."DespachadoEnUtc" := NULL;
                        NEW."ReclamadoHastaUtc" := NULL;
                    END IF;
                    RETURN NEW;
                END
                $$;
                REVOKE ALL ON FUNCTION public.conservar_aviso_vigencia_inbound() FROM PUBLIC;
                CREATE TRIGGER conservar_aviso_vigencia_inbound BEFORE UPDATE OF "Estado" ON public."EventosBandejaSalida"
                    FOR EACH ROW WHEN (NEW."Tipo" = 'Inbound.VigenciaContratoAcceso' AND NEW."Estado" = 1)
                    EXECUTE FUNCTION public.conservar_aviso_vigencia_inbound();

                -- El escritor anterior ya tiene el exclusivo, pero podría enviar la fecha antigua del hecho.
                CREATE FUNCTION public.fechar_cambio_inbound_anterior() RETURNS trigger
                LANGUAGE plpgsql SET search_path TO 'pg_catalog', 'pg_temp' AS $$
                BEGIN
                    NEW."FechaEfecto" := (clock_timestamp() AT TIME ZONE 'Europe/Madrid')::date;
                    RETURN NEW;
                END
                $$;
                REVOKE ALL ON FUNCTION public.fechar_cambio_inbound_anterior() FROM PUBLIC;
                CREATE TRIGGER fechar_cambio_inbound_anterior BEFORE INSERT ON public."CambiosCumplimientoInbound"
                    FOR EACH ROW WHEN (NOT NEW."FechadoAlProcesar") EXECUTE FUNCTION public.fechar_cambio_inbound_anterior();
                """);
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                LOCK TABLE public."ContratosAcceso", public."VigenciasCumplimientoInbound" IN ACCESS EXCLUSIVE MODE;
                DO $migracion$
                BEGIN
                    IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles
                        WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                        RAISE EXCEPTION 'El migrador debe ver todos los Tenants TCE.' USING ERRCODE = '42501';
                    END IF;
                    IF pg_catalog.row_security_active('public."ContratosAcceso"'::regclass)
                        OR pg_catalog.row_security_active('public."VigenciasCumplimientoInbound"'::regclass) THEN
                        RAISE EXCEPTION 'El migrador sigue sujeto a RLS.' USING ERRCODE = '42501';
                    END IF;
                    -- Solo se puede reconstruir la foto inicial. Incluso la primera observación
                    -- puede tener una fecha de efecto posterior al inicio o un fin ya modificado.
                    IF EXISTS (SELECT 1 FROM public."VigenciasCumplimientoInbound" v
                        JOIN public."ContratosAcceso" c ON (c."TenantId", c."Id") = (v."TenantId", v."ContratoAccesoId")
                        WHERE v."Revision" <> 1 OR v."InicioCobertura" <> c."FechaInicio"
                            OR v."FechaEfecto" > c."FechaInicio"
                            OR v."FechaFin" IS DISTINCT FROM c."FechaFin") THEN
                        RAISE EXCEPTION 'No se puede descartar el historial de vigencias de cumplimiento Inbound.';
                    END IF;
                END
                $migracion$;
                DROP TRIGGER avisar_vigencia_inbound ON public."ContratosAcceso";
                DROP FUNCTION public.avisar_vigencia_inbound();
                DROP TRIGGER avisar_retirada_participacion_inbound ON public."ParticipacionesContratoAcceso";
                DROP FUNCTION public.avisar_retirada_participacion_inbound();
                DROP TRIGGER conservar_aviso_vigencia_inbound ON public."EventosBandejaSalida";
                DROP FUNCTION public.conservar_aviso_vigencia_inbound();
                DROP TRIGGER fechar_cambio_inbound_anterior ON public."CambiosCumplimientoInbound";
                DROP FUNCTION public.fechar_cambio_inbound_anterior();
                """);
            // Las bajas quedan en el historial documental anterior. Otro Up reconoce el
            // último valor nulo de cada día y no duplica ni la baja ni su revisión.
            migrationBuilder.DropColumn("FechadoAlProcesar", "CambiosCumplimientoInbound");
            migrationBuilder.DropTable("VigenciasCumplimientoInbound");
            migrationBuilder.Sql("DROP FUNCTION public.vigencia_inbound_solo_insercion();");
        }
    }
}
