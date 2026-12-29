using System;

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>
    /// SQL de lo que ve y puede hacer el Tenant TEC cuando el Tenant TCE da de baja el Centro de un contrato. No es una migración: la
    /// usa la que lo instala.
    /// <list type="bullet">
    /// <item><c>app_inbound_tec_estado_centros</c> dice qué contratos suyos tienen el Centro de baja. Las lecturas de requerimientos
    /// y de contratos no cambian: con esta marca, la aplicación deja de pedir documentos y conserva la consulta de lo entregado.
    /// <c>OcupaPlazas</c> dice en cuáles se puede preguntar además por el límite: las condiciones de
    /// <c>app_inbound_tec_limites_superados</c>, que no mira el Centro porque los ya asignados siguen contando.</item>
    /// <item>Asignar Trabajadores y aceptar el contrato exigen el Centro sin baja. Rechazar el contrato, no.</item>
    /// </list>
    /// Las firmas existentes no cambian, así que la versión anterior de la aplicación sigue funcionando durante el relevo.
    /// </summary>
    public static class CentroEliminadoParaTecInbound
    {
        private const string Asignable = "public.app_inbound_tec_participacion_asignable(uuid)";
        private const string Decidir = "public.app_inbound_tec_decidir_contrato(uuid, boolean)";

        private const string SinCierre = "AND c.\"FechaCierreReal\" IS NULL";
        private const string Pendiente = "AND c.\"Estado\" = 'PendienteDeConfirmar'";

        private const string CentroVigente =
            "EXISTS (SELECT 1 FROM public.\"Centros\" z WHERE z.\"TenantId\" = c.\"TenantId\" AND z.\"Id\" = c.\"CentroId\" AND NOT z.\"EstaEliminado\")";

        private const string SinCierreConCentro = SinCierre + " AND " + CentroVigente;
        private const string PendienteConCentro = Pendiente + " AND (NOT p_aceptar OR " + CentroVigente + ")";

        // La misma puerta que app_inbound_tec_contratos_vinculados. La baja y el cómputo de plazas se leen
        // en la misma fila para que restaurar el Centro entre lecturas no pueda ocultar una plaza ocupada.
        private const string Contratos = $$"""

            CREATE FUNCTION public.app_inbound_tec_estado_centros()
            RETURNS TABLE("ContratoAccesoId" uuid, "CentroEliminado" boolean, "OcupaPlazas" boolean)
            LANGUAGE plpgsql
            SECURITY DEFINER
            SET search_path TO 'pg_catalog', 'pg_temp'
            AS $function$
            #variable_conflict use_column
            DECLARE
                v_tec uuid;
                v_hoy date := (pg_catalog.now() AT TIME ZONE 'Europe/Madrid')::date;
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles
                                WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                    RAISE EXCEPTION 'El rol % no evita la RLS: la lectura Inbound no puede comprobar los datos del Tenant propietario', current_user;
                END IF;
                IF NOT COALESCE(public.app_ctx_valido(), false) OR public.app_ctx_tenant_id() IS NULL OR public.app_ctx_usuario_id() IS NULL THEN
                    RAISE EXCEPTION 'Sin contexto firmado con Tenant y usuario: no se lee nada de otro Tenant.' USING ERRCODE = '42501';
                END IF;
                v_tec := public.app_ctx_tenant_id();
                RETURN QUERY
                    SELECT c."Id", NOT {{CentroVigente}},
                           c."TenantContratistaId" IS NOT DISTINCT FROM v_tec
                               AND c."Estado" IN ('PendienteDeConfirmar', 'Activo', 'Suspendido') AND c."FechaCierreReal" IS NULL
                               AND EXISTS (SELECT 1 FROM public."ParticipacionesContratoAcceso" pa
                                            WHERE pa."TenantId" = c."TenantId" AND pa."ContratoAccesoId" = c."Id"
                                              AND pa."TenantContratistaId" = v_tec AND NOT pa."EstaEliminado" AND pa."Estado" = 'Activa')
                      FROM public."ContratosAcceso" c
                     WHERE EXISTS (SELECT 1 FROM public."ParticipacionesContratoAcceso" pa
                                    WHERE pa."TenantId" = c."TenantId" AND pa."ContratoAccesoId" = c."Id"
                                      AND pa."TenantContratistaId" = v_tec
                                      AND NOT pa."EstaEliminado"
                                      AND (pa."Estado" = 'Activa' OR (pa."Estado" = 'Retirada' AND v_hoy < pa."FechaRetirada")))
                       AND c."TenantId" <> v_tec
                       AND NOT c."EstaEliminado"
                       AND EXISTS (SELECT 1 FROM public."ProductosContratados" pc
                                    WHERE pc."TenantId" = c."TenantId" AND pc."Linea" = 'Inbound'
                                      AND pc."Estado" = 'Vigente' AND NOT pc."EstaEliminado"
                                      AND pc."VigenteDesdeUtc" <= pg_catalog.clock_timestamp());
            END;
            $function$;
            REVOKE ALL ON FUNCTION public.app_inbound_tec_estado_centros() FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;
            GRANT EXECUTE ON FUNCTION public.app_inbound_tec_estado_centros() TO cae_app_runtime;

            """;

        public static string Crea { get; } =
            (PropietarioFuncionesInbound.Comprobar + "\n" + Contratos
             + Reescribir(Asignable, SinCierre, SinCierreConCentro, 1) + "\n"
             + Reescribir(Decidir, Pendiente, PendienteConCentro, 2)).ReplaceLineEndings("\n");

        /// <summary>Antes hay que volver a la versión anterior de la aplicación: la que usa la marca no funciona sin su función.</summary>
        public static string Quita { get; } =
            (PropietarioFuncionesInbound.Comprobar + "\n"
             + Reescribir(Decidir, PendienteConCentro, Pendiente, 2) + "\n"
             + Reescribir(Asignable, SinCierreConCentro, SinCierre, 1) + """

            DROP FUNCTION public.app_inbound_tec_estado_centros();
            """).ReplaceLineEndings("\n");

        // Reescritura por texto, como CopiaCertificadoAptitudInbound: conserva el cuerpo vigente, el propietario y los permisos.
        private static string Reescribir(string funcion, string antes, string despues, int veces) => $$"""
            DO $migracion$
            DECLARE
                funcion regprocedure := '{{funcion}}'::regprocedure;
                definicion text := pg_catalog.pg_get_functiondef(funcion);
                antes text := '{{antes.Replace("'", "''", StringComparison.Ordinal)}}';
            BEGIN
                IF (length(definicion) - length(replace(definicion, antes, ''))) / length(antes) <> {{veces}} THEN
                    RAISE EXCEPTION 'No se puede reescribir de forma inequívoca la función %: se esperaba {{veces}} veces «%».', funcion, antes;
                END IF;
                EXECUTE replace(definicion, antes, '{{despues.Replace("'", "''", StringComparison.Ordinal)}}');
            END
            $migracion$;
            """;
    }
}
