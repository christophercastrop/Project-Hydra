using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>
    /// Control de acceso físico, AF-04 (carné del Trabajador, tarjeta 40): <c>app_inbound_tec_credenciales()</c>. El Tenant
    /// TEC del contexto firmado lee las credenciales de acceso que cada Tenant TCE emitió a sus Trabajadores, para descargar
    /// el carné de cada uno por separado. La credencial vive en el Tenant TCE, que es su Tenant propietario
    /// (<c>CredencialesAcceso</c>, AF-02), y la RLS <c>aislamiento_tenant</c> no deja al Tenant TEC ver nada de ella.
    /// <para>
    /// Qué filas: una por credencial y Centro. De cada Trabajador y Tenant TCE sale una sola credencial, la Emitida si la hay y
    /// si no la última, para que un carné revocado o caducado se vea como no disponible en vez de desaparecer. Solo credenciales
    /// cuyo origen es el Tenant TEC del contexto (<c>"TenantOrigenId" = app_ctx_tenant_id()</c>), no eliminadas, y solo por un
    /// contrato de acceso que pasa el mismo gate D10 que <c>app_inbound_tec_requerimientos()</c> (texto idéntico, vinculado al
    /// Tenant TEC del contexto) y en el que el Trabajador tiene alguna evidencia no eliminada de ese origen, en cualquier
    /// estado: el supuesto H5 de AF-02, más amplio que el de la emisión, que exige una evidencia Aceptada. La portería
    /// recalcula el veredicto en cada lectura. Los Centros del carné son los de esos contratos.
    /// </para>
    /// <para>
    /// Qué columnas (P-4): ninguna identifica a una persona del Tenant TCE. Ni quién emitió, regeneró o revocó, ni el motivo de
    /// la revocación, ni la instantánea del sujeto (nombre y documento salen del propio Trabajador del Tenant TEC, por
    /// <c>"TrabajadorOrigenId"</c>). <c>"Disponible"</c> es solo si la credencial está Emitida: un carné no disponible no dice
    /// por qué, y sin disponibilidad no salen ni la serie ni la fecha hasta la que vale, de modo que no hay con qué firmar.
    /// El token firmado no lo da la base: la clave privada vive fuera de PostgreSQL (AF-03), y lo firma la aplicación con la
    /// credencial, la serie y los Centros que devuelve esta función. <c>"VigenteHasta"</c> es el último día que cubre el
    /// contrato en ese Centro (nulo si alguno no tiene fin) y <c>"FechaDatosUtc"</c> el instante de la lectura, la fecha de
    /// los datos que lleva el carné (D-2).
    /// </para>
    /// <para>
    /// Mismo contrato que <c>app_inbound_tec_veredictos()</c>: plpgsql <c>SECURITY DEFINER</c> con el propietario de las
    /// migraciones, <c>search_path</c> fijo y nombres cualificados; sin contexto firmado con Tenant y usuario lanza 42501; si su
    /// propietario no evita la RLS, falla cerrada. El Tenant TEC sale de <c>app_ctx_tenant_id()</c>, nunca de un parámetro ni de
    /// la GUC suelta. <c>VOLATILE</c> por <c>clock_timestamp()</c>. <c>EXECUTE</c> solo para <c>cae_app_runtime</c>. No toca
    /// ninguna tabla ni ninguna política y es compatible con la ranura anterior, que no la llama.
    /// </para>
    /// </summary>
    public partial class AnadeLecturaCredencialesTec : Migration
    {
        public const string CreaFuncionCredencialesTec =
            """
            CREATE FUNCTION public.app_inbound_tec_credenciales()
                RETURNS TABLE("CredencialId" uuid, "TenantTceId" uuid, "TenantTceNombre" text, "TrabajadorOrigenId" uuid,
                              "Disponible" boolean, "Serie" integer, "CentroId" uuid, "CentroNombre" text, "VigenteHasta" date,
                              "FechaDatosUtc" timestamp with time zone)
                LANGUAGE plpgsql VOLATILE SECURITY DEFINER
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
            #variable_conflict use_column
            DECLARE
                v_tec uuid;
                v_hoy date;
                v_ahora timestamp with time zone;
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles
                                WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                    RAISE EXCEPTION 'El rol % no evita la RLS: la lectura Inbound no puede comprobar los datos del Tenant propietario', current_user;
                END IF;
                IF NOT COALESCE(public.app_ctx_valido(), false) OR public.app_ctx_tenant_id() IS NULL OR public.app_ctx_usuario_id() IS NULL THEN
                    RAISE EXCEPTION 'Sin contexto firmado con Tenant y usuario: no se lee nada de otro Tenant.' USING ERRCODE = '42501';
                END IF;
                v_tec := public.app_ctx_tenant_id();
                v_hoy := (pg_catalog.now() AT TIME ZONE 'Europe/Madrid')::date;
                v_ahora := pg_catalog.clock_timestamp();
                RETURN QUERY
                    WITH credencial AS (
                        SELECT DISTINCT ON (cr."TenantId", cr."TrabajadorOrigenId")
                               cr."Id", cr."TenantId", cr."TrabajadorOrigenId", cr."Serie", (cr."Estado" = 'Emitida') AS disponible
                          FROM public."CredencialesAcceso" cr
                         WHERE cr."TenantOrigenId" = v_tec
                           AND NOT cr."EstaEliminado"
                         ORDER BY cr."TenantId", cr."TrabajadorOrigenId", (cr."Estado" = 'Emitida') DESC, cr."EmitidaEnUtc" DESC, cr."Id"
                    )
                    SELECT v."Id", v."TenantId", tn."Nombre"::text, v."TrabajadorOrigenId", v.disponible,
                           CASE WHEN v.disponible THEN v."Serie" END,
                           ce."Id", ce."Nombre"::text,
                           CASE WHEN v.disponible AND NOT bool_or(c."FechaFin" IS NULL) THEN max(c."FechaFin") END,
                           v_ahora
                      FROM credencial v
                      JOIN public."Tenants" tn ON tn."Id" = v."TenantId"
                      JOIN public."ContratosAcceso" c ON c."TenantId" = v."TenantId"
                      JOIN public."Centros" ce ON ce."TenantId" = c."TenantId" AND ce."Id" = c."CentroId"
                     WHERE c."TenantContratistaId" = v_tec
                       AND NOT c."EstaEliminado"
                       AND c."Estado" = 'Activo'
                       AND c."FechaCierreReal" IS NULL
                       AND c."FechaInicio" <= v_hoy
                       AND (c."FechaFin" IS NULL OR v_hoy <= c."FechaFin")
                       AND EXISTS (SELECT 1 FROM public."ProductosContratados" pc
                                    WHERE pc."TenantId" = c."TenantId" AND pc."Linea" = 'Inbound'
                                      AND pc."Estado" = 'Vigente' AND NOT pc."EstaEliminado"
                                      AND pc."VigenteDesdeUtc" <= pg_catalog.clock_timestamp())
                       AND EXISTS (SELECT 1 FROM public."EvidenciasInbound" e
                                    WHERE e."TenantId" = c."TenantId" AND e."ContratoAccesoId" = c."Id"
                                      AND e."TenantOrigenId" = v_tec AND e."TrabajadorOrigenId" = v."TrabajadorOrigenId"
                                      AND NOT e."EstaEliminado")
                     GROUP BY v."Id", v."TenantId", tn."Nombre", v."TrabajadorOrigenId", v.disponible, v."Serie", ce."Id", ce."Nombre"
                     ORDER BY tn."Nombre", v."TenantId", v."TrabajadorOrigenId", ce."Nombre", ce."Id";
            END;
            $$;
            REVOKE ALL ON FUNCTION public.app_inbound_tec_credenciales() FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;
            GRANT EXECUTE ON FUNCTION public.app_inbound_tec_credenciales() TO cae_app_runtime;
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(CreaFuncionCredencialesTec);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP FUNCTION IF EXISTS public.app_inbound_tec_credenciales();");
        }
    }
}
