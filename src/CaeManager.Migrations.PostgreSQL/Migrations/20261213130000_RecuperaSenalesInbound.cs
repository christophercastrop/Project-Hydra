using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>Recuperación de la señal de un Documento desde la bandeja de salida del Tenant TEC (#184).</summary>
    public partial class RecuperaSenalesInbound : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                CREATE FUNCTION public.app_inbound_recuperar_senal(p_evento uuid)
                    RETURNS void
                    LANGUAGE plpgsql VOLATILE SECURITY DEFINER
                    SET search_path TO 'pg_catalog', 'pg_temp'
                    AS $$
                DECLARE
                    v_tec uuid;
                    v_documento uuid;
                    v_hoy date;
                BEGIN
                    IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles
                                    WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                        RAISE EXCEPTION 'El rol % no evita la RLS: no puede comprobar los datos del Tenant propietario', current_user;
                    END IF;
                    -- El sexto campo de la carga v1 también está cubierto por la firma. Un usuario nulo
                    -- por sí solo no distingue el ámbito explícito de Sistema del arranque o del sellado.
                    SELECT tenant_id INTO v_tec FROM public.app_contexto_validado()
                     WHERE valido AND usuario_id IS NULL
                       AND pg_catalog.split_part(pg_catalog.current_setting('app.contexto', true), '|', 6) = 'ambito';
                    IF v_tec IS NULL THEN
                        RAISE EXCEPTION 'Se requiere el contexto firmado de Sistema del Tenant TEC.' USING ERRCODE = '42501';
                    END IF;
                    IF pg_catalog.current_setting('transaction_isolation') <> 'read committed' THEN
                        RAISE EXCEPTION 'La recuperación exige una lectura vigente en READ COMMITTED.' USING ERRCODE = '25000';
                    END IF;

                    -- El cierre del evento es posterior al COMMIT de la marca. Entre ambos ya está entregado.
                    SELECT e."AgregadoId" INTO v_documento
                      FROM public."EventosBandejaSalida" e
                     WHERE e."TenantId" = v_tec AND e."Id" = p_evento
                       AND e."Tipo" = 'Inbound.DocumentoSubidoPorTec' AND e."VersionEsquema" = 1
                       AND e."Estado" = 0 AND e."DespachadoEnUtc" IS NULL
                       AND e."ClaveIdempotencia" = e."AgregadoId"::text
                       AND e."Payload" = pg_catalog.jsonb_build_object('DocumentoId', e."AgregadoId")
                       AND NOT EXISTS (SELECT 1 FROM public."ProcesamientosEventoBandejaSalida" p
                                        WHERE p."TenantId" = v_tec AND p."EventoId" = e."Id"
                                          AND p."Suscriptor" = 'Inbound.RecuperarSenalDocumento')
                       FOR UPDATE OF e;
                    IF NOT FOUND THEN
                        RAISE EXCEPTION 'No hay un evento de subida pendiente para este Tenant TEC.' USING ERRCODE = '42501';
                    END IF;

                    -- Mismo corte X-1 que app_inbound_senalar para DocumentoSubido. Sin lectura vigente se
                    -- confirma la marca sin avisar. Una entrega inmediata ya procesada también cuenta.
                    v_hoy := (pg_catalog.now() AT TIME ZONE 'Europe/Madrid')::date;
                    INSERT INTO public."SenalesInbound" ("Id", "TenantId", "TenantOrigenId", "ContratoAccesoId", "Tipo", "ObjetoId", "CreadaEnUtc")
                    SELECT public.app_inbound_nuevo_id(), c."TenantId", v_tec, c."Id", 'DocumentoSubido', v_documento, pg_catalog.now()
                      FROM public."ContratosAcceso" c
                      CROSS JOIN LATERAL public.app_inbound_lectura_del_contrato(c."TenantId", c."Id", v_hoy) l
                     WHERE c."TenantContratistaId" = v_tec AND c."TenantId" <> v_tec
                       AND l.tenant_contratista = v_tec
                       AND EXISTS (SELECT 1 FROM public.app_inbound_documentos_del_contrato(v_tec, c."TenantId", c."Id", l.centro_id) x
                                    WHERE x = v_documento)
                       AND NOT EXISTS (SELECT 1 FROM public."SenalesInbound" s
                                        WHERE s."TenantId" = c."TenantId" AND s."ContratoAccesoId" = c."Id"
                                          AND s."Tipo" = 'DocumentoSubido' AND s."ObjetoId" = v_documento)
                    ON CONFLICT ("TenantId", "ContratoAccesoId", "Tipo", "ObjetoId") WHERE "ProcesadaEnUtc" IS NULL DO NOTHING;
                END;
                $$;
                REVOKE ALL ON FUNCTION public.app_inbound_recuperar_senal(uuid) FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;
                GRANT EXECUTE ON FUNCTION public.app_inbound_recuperar_senal(uuid) TO cae_app_runtime;

                -- Disparadores con los permisos del invocante, limitados al tipo nuevo.
                CREATE FUNCTION public.conservar_senal_documento_inbound() RETURNS trigger
                LANGUAGE plpgsql SET search_path TO 'pg_catalog', 'pg_temp' AS $$
                BEGIN
                    IF TG_OP = 'INSERT' THEN
                        -- El runtime puede insertar eventos. Sistema no puede fabricarse uno para pedir
                        -- una señal libre. El productor necesita la misma identidad que la vía inmediata.
                        IF NOT COALESCE(public.app_ctx_valido(), false) OR public.app_ctx_usuario_id() IS NULL
                           OR public.app_ctx_tenant_id() IS DISTINCT FROM NEW."TenantId" THEN
                            RAISE EXCEPTION 'Registrar la subida exige Tenant TEC y usuario firmados.' USING ERRCODE = '42501';
                        END IF;
                        -- Dejar dos minutos a la entrega inmediata. Al quinto fallo del despachador el evento
                        -- queda en Fallido. Las subidas que atiende la versión anterior durante el relevo
                        -- no registran evento y solo tienen la vía inmediata.
                        NEW."SiguienteIntentoEnUtc" := NEW."OcurridoEnUtc" + interval '2 minutes';
                        RETURN NEW;
                    END IF;
                    -- Como en conservar_aviso_vigencia_inbound, el despachador anterior no reconoce el tipo.
                    IF NOT EXISTS (SELECT 1 FROM public."ProcesamientosEventoBandejaSalida"
                                    WHERE "TenantId" = NEW."TenantId" AND "EventoId" = NEW."Id"
                                      AND "Suscriptor" = 'Inbound.RecuperarSenalDocumento') THEN
                        NEW."Estado" := 0;
                        NEW."SiguienteIntentoEnUtc" := NEW."DespachadoEnUtc" + interval '2 minutes';
                        NEW."DespachadoEnUtc" := NULL;
                        NEW."ReclamadoHastaUtc" := NULL;
                    END IF;
                    RETURN NEW;
                END
                $$;
                REVOKE ALL ON FUNCTION public.conservar_senal_documento_inbound() FROM PUBLIC;
                CREATE TRIGGER registrar_senal_documento_inbound BEFORE INSERT ON public."EventosBandejaSalida"
                    FOR EACH ROW WHEN (NEW."Tipo" = 'Inbound.DocumentoSubidoPorTec')
                    EXECUTE FUNCTION public.conservar_senal_documento_inbound();
                CREATE TRIGGER conservar_senal_documento_inbound BEFORE UPDATE OF "Estado" ON public."EventosBandejaSalida"
                    FOR EACH ROW WHEN (NEW."Tipo" = 'Inbound.DocumentoSubidoPorTec' AND NEW."Estado" = 1)
                    EXECUTE FUNCTION public.conservar_senal_documento_inbound();
                """);
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP TRIGGER registrar_senal_documento_inbound ON public."EventosBandejaSalida";
                DROP TRIGGER conservar_senal_documento_inbound ON public."EventosBandejaSalida";
                DROP FUNCTION public.conservar_senal_documento_inbound();
                DROP FUNCTION public.app_inbound_recuperar_senal(uuid);
                """);
        }
    }
}
