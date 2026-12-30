namespace CaeManager.Migrations.PostgreSQL.Migrations;

/// <summary>Tras añadir FinPorCierre (date nullable). Ninguna función es una vía de ejecución del runtime.</summary>
internal static class FinAsignacionesPorCierre
{
    public const string Aplicar = PropietarioFuncionesInbound.Comprobar + "\n" + """
        -- La política de escritura del Tenant propietario de la Asignación permite retirarla,
        -- pero solo el cierre del contrato puede fijar su fin. El invocador del UPDATE en cascada
        -- es el propietario comprobado de la función elevada. El runtime nunca elige este valor.
        CREATE FUNCTION public.app_inbound_proteger_fin_asignacion() RETURNS trigger
        LANGUAGE plpgsql SECURITY INVOKER SET search_path = pg_catalog, pg_temp AS $f$
        BEGIN
            IF OLD."FinPorCierre" IS NOT NULL OR NEW."FinPorCierre" IS NULL
               OR NOT EXISTS (SELECT FROM pg_catalog.pg_class c WHERE c.oid = 'public."ContratosAcceso"'::regclass
                              AND pg_catalog.pg_get_userbyid(c.relowner) = current_user) THEN
                RAISE EXCEPTION 'B095: el fin de la Asignación corresponde al contrato' USING ERRCODE = '42501';
            END IF;
            RETURN NEW;
        END;
        $f$;
        REVOKE ALL ON FUNCTION public.app_inbound_proteger_fin_asignacion()
            FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
        CREATE TRIGGER "TR_AsignacionesTrabajadorContrato_ProtegerFin" BEFORE UPDATE OF "FinPorCierre"
            ON public."AsignacionesTrabajadorContratoAcceso"
            FOR EACH ROW WHEN (OLD."FinPorCierre" IS DISTINCT FROM NEW."FinPorCierre")
            EXECUTE FUNCTION public.app_inbound_proteger_fin_asignacion();

        CREATE FUNCTION public.app_inbound_fin_asignaciones_por_cierre() RETURNS trigger
        LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $f$
        BEGIN
            IF TG_RELID <> 'public."ContratosAcceso"'::regclass OR TG_OP <> 'UPDATE' THEN
                RAISE EXCEPTION 'B095: origen de cierre incorrecto';
            END IF;
            UPDATE public."AsignacionesTrabajadorContratoAcceso" a
               SET "FinPorCierre" = NEW."FechaCierreReal"
             WHERE a."TenantTceId" = NEW."TenantId" AND a."ContratoAccesoId" = NEW."Id"
               AND a."CentroId" = NEW."CentroId" AND a."TenantId" <> NEW."TenantId"
               AND a."FinPorCierre" IS NULL AND a."RetiradaEnUtc" IS NULL AND a."Estado" <> 'Rechazada'
               AND EXISTS (SELECT FROM public."ParticipacionesContratoAcceso" p
                           WHERE p."TenantId" = NEW."TenantId" AND p."ContratoAccesoId" = NEW."Id"
                             AND p."TenantContratistaId" = a."TenantId" AND NOT p."EstaEliminado");
            RETURN NEW;
        END;
        $f$;
        REVOKE ALL ON FUNCTION public.app_inbound_fin_asignaciones_por_cierre()
            FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
        CREATE TRIGGER "TR_ContratosAcceso_FinAsignaciones" AFTER UPDATE OF "FechaCierreReal" ON public."ContratosAcceso"
            FOR EACH ROW WHEN (OLD."FechaCierreReal" IS NULL AND NEW."FechaCierreReal" IS NOT NULL
                                AND NEW."Estado" IN ('Activo','Finalizado','Suspendido') AND NOT NEW."EstaEliminado")
            EXECUTE FUNCTION public.app_inbound_fin_asignaciones_por_cierre();

        -- La inserción y el cierre se ordenan sobre la misma fila. El origen nunca elige la fecha.
        CREATE FUNCTION public.app_inbound_fin_al_asignar() RETURNS trigger
        LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $f$
        DECLARE
            cierre date;
        BEGIN
            IF TG_RELID <> 'public."AsignacionesTrabajadorContratoAcceso"'::regclass OR TG_OP <> 'INSERT'
               OR NEW."FinPorCierre" IS NOT NULL THEN
                RAISE EXCEPTION 'B095: el fin de la Asignación corresponde al contrato';
            END IF;
            -- No se devuelve al emisor la fecha de otro Tenant a través de INSERT RETURNING.
            -- El cierre ya anotado impide una nueva Asignación por esta vía.
            SELECT c."FechaCierreReal" INTO cierre
              FROM public."ContratosAcceso" c
             WHERE c."TenantId" = NEW."TenantTceId" AND c."Id" = NEW."ContratoAccesoId"
               AND c."CentroId" = NEW."CentroId" AND NEW."TenantId" <> c."TenantId"
               AND NOT c."EstaEliminado" AND c."Estado" IN ('Activo','Finalizado','Suspendido','PendienteDeConfirmar')
               AND EXISTS (SELECT FROM public."ParticipacionesContratoAcceso" p
                           WHERE p."TenantId" = c."TenantId" AND p."ContratoAccesoId" = c."Id"
                             AND p."TenantContratistaId" = NEW."TenantId" AND NOT p."EstaEliminado"
                             AND p."Estado" = 'Activa')
             FOR SHARE OF c;
            IF FOUND AND cierre IS NOT NULL THEN
                RAISE EXCEPTION 'B095: el contrato no admite nuevas Asignaciones' USING ERRCODE = 'check_violation';
            END IF;
            RETURN NEW;
        END;
        $f$;
        REVOKE ALL ON FUNCTION public.app_inbound_fin_al_asignar()
            FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
        -- AFTER: las políticas de inserción ya han validado el Tenant propietario y la procedencia
        -- antes de que el disparador consulte o bloquee el contrato del otro Tenant.
        CREATE TRIGGER "TR_AsignacionesTrabajadorContrato_Fin" AFTER INSERT ON public."AsignacionesTrabajadorContratoAcceso"
            FOR EACH ROW EXECUTE FUNCTION public.app_inbound_fin_al_asignar();

        UPDATE public."AsignacionesTrabajadorContratoAcceso" a
           SET "FinPorCierre" = c."FechaCierreReal"
          FROM public."ContratosAcceso" c
         WHERE a."TenantTceId" = c."TenantId" AND a."ContratoAccesoId" = c."Id" AND a."CentroId" = c."CentroId"
           AND a."TenantId" <> c."TenantId" AND c."FechaCierreReal" IS NOT NULL
           AND c."Estado" IN ('Activo','Finalizado','Suspendido') AND NOT c."EstaEliminado"
           AND a."FinPorCierre" IS NULL AND a."RetiradaEnUtc" IS NULL AND a."Estado" <> 'Rechazada'
           AND EXISTS (SELECT FROM public."ParticipacionesContratoAcceso" p
                       WHERE p."TenantId" = c."TenantId" AND p."ContratoAccesoId" = c."Id"
                         AND p."TenantContratistaId" = a."TenantId" AND NOT p."EstaEliminado");
        """;

    public const string Revertir = PropietarioFuncionesInbound.Comprobar + "\n" + """
        LOCK TABLE public."ContratosAcceso", public."AsignacionesTrabajadorContratoAcceso" IN ACCESS EXCLUSIVE MODE;
        DO $b095$
        BEGIN
            IF EXISTS (SELECT FROM public."AsignacionesTrabajadorContratoAcceso" WHERE "FinPorCierre" IS NOT NULL) THEN
                RAISE EXCEPTION 'B095: la reversión perdería fechas de cierre de Asignaciones.';
            END IF;
        END;
        $b095$;

        DROP TRIGGER "TR_AsignacionesTrabajadorContrato_Fin" ON public."AsignacionesTrabajadorContratoAcceso";
        DROP TRIGGER "TR_ContratosAcceso_FinAsignaciones" ON public."ContratosAcceso";
        DROP TRIGGER "TR_AsignacionesTrabajadorContrato_ProtegerFin" ON public."AsignacionesTrabajadorContratoAcceso";
        DROP FUNCTION public.app_inbound_proteger_fin_asignacion();
        DROP FUNCTION public.app_inbound_fin_al_asignar();
        DROP FUNCTION public.app_inbound_fin_asignaciones_por_cierre();
        """;
}
