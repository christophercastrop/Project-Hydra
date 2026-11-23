using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>
    /// Control de acceso físico, AF-15 (Mis ingresos, tarjeta 44): <c>app_inbound_tec_ingresos(p_desde, p_hasta)</c>. El Tenant
    /// TEC del contexto firmado lee las entradas y salidas de sus Trabajadores en los Centros de cada Tenant TCE. La bitácora
    /// vive en el Tenant TCE, que es su Tenant propietario (<c>RegistrosAcceso</c>, AF-06a), y la RLS <c>aislamiento_tenant</c>
    /// no deja al Tenant TEC ver nada de ella.
    /// <para>
    /// Qué filas: una por entrada cuyo día peninsular está entre <c>p_desde</c> y <c>p_hasta</c>, ambos incluidos (sin rango o
    /// con el rango al revés, ninguna). Solo entradas cuyo sujeto tiene como origen el Tenant TEC del contexto
    /// (<c>"TenantOrigenId" = app_ctx_tenant_id()</c>): los Trabajadores de una subcontrata, que es otro Tenant TEC, quedan
    /// fuera hasta que X-9 diseñe el acto que lo permita. Y solo por un contrato de acceso que pasa el mismo gate D10 que
    /// <c>app_inbound_tec_requerimientos()</c> (texto idéntico, vinculado al Tenant TEC del contexto).
    /// </para>
    /// <para>
    /// Emparejado: la salida de una entrada es la primera salida del mismo Trabajador y origen en el mismo Centro, el mismo
    /// Tenant TCE y el mismo contrato de acceso que la entrada, no anterior a ella y sin otra entrada del mismo contrato entre
    /// las dos. Sin ella, salida y medio de salida nulos. Dos entradas en el mismo instante reciben la misma salida. La entrada
    /// ya está acotada a un contrato que pasa el gate D10 para el Tenant TEC del contexto, así que la salida elegida y las
    /// entradas que cortan el emparejado también: el Tenant TEC nunca ve la hora ni el medio de una salida registrada por el
    /// contrato de otro Tenant TEC principal (X-9), ni una entrada de ese contrato le corta el emparejado. Es fail-closed: una
    /// salida por otro contrato deja la entrada sin salida. <c>"ContratoAccesoId"</c> es <c>NOT NULL</c> en
    /// <c>RegistrosAcceso</c> (AF-06a) y la igualdad con un nulo no se cumple, así que un nulo tampoco abre el filtro.
    /// Difiere a propósito del emparejado de la bitácora del Tenant TCE (AF-08), que no mira el contrato porque allí todo es
    /// del Tenant TCE: aquí solo se muestra menos. Igualar AF-08 es un seguimiento aparte.
    /// </para>
    /// <para>
    /// Qué columnas (P-4): ninguna identifica a una persona del Tenant TCE. Ni quién registró (<c>"RegistradoPorUsuarioId"</c>),
    /// ni el punto de acceso, ni el veredicto al registrar, ni la instantánea del nombre del sujeto: el nombre sale del propio
    /// Trabajador del Tenant TEC, por <c>"TrabajadorOrigenId"</c>. El medio sí, porque es una columna del contrato de AF-15.
    /// </para>
    /// <para>
    /// Mismo contrato que <c>app_inbound_tec_credenciales()</c>: plpgsql <c>SECURITY DEFINER</c> con el propietario de las
    /// migraciones, <c>search_path</c> fijo y nombres cualificados; sin contexto firmado con Tenant y usuario lanza 42501; si su
    /// propietario no evita la RLS, falla cerrada. El Tenant TEC sale de <c>app_ctx_tenant_id()</c>, nunca de un parámetro ni de
    /// la GUC suelta: los dos parámetros son solo el rango de fechas. <c>VOLATILE</c> por <c>clock_timestamp()</c>.
    /// <c>EXECUTE</c> solo para <c>cae_app_runtime</c>. No toca ninguna tabla ni ninguna política y es compatible con la ranura
    /// anterior, que no la llama.
    /// </para>
    /// </summary>
    public partial class AnadeLecturaIngresosTec : Migration
    {
        public const string CreaFuncionIngresosTec =
            """
            CREATE FUNCTION public.app_inbound_tec_ingresos(p_desde date, p_hasta date)
                RETURNS TABLE("TenantTceId" uuid, "TenantTceNombre" text, "CentroId" uuid, "CentroNombre" text,
                              "TrabajadorOrigenId" uuid, "EntradaUtc" timestamp with time zone, "MedioEntrada" text,
                              "SalidaUtc" timestamp with time zone, "MedioSalida" text)
                LANGUAGE plpgsql VOLATILE SECURITY DEFINER
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
            #variable_conflict use_column
            DECLARE
                v_tec uuid;
                v_hoy date;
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
                IF p_desde IS NULL OR p_hasta IS NULL OR p_hasta < p_desde THEN
                    RETURN;
                END IF;
                RETURN QUERY
                    SELECT e."TenantId", tn."Nombre"::text, ce."Id", ce."Nombre"::text, e."TrabajadorOrigenId",
                           e."OcurridoEnUtc", e."Medio"::text, s."OcurridoEnUtc", s."Medio"::text
                      FROM public."RegistrosAcceso" e
                      JOIN public."ContratosAcceso" c ON c."TenantId" = e."TenantId" AND c."Id" = e."ContratoAccesoId"
                      JOIN public."Tenants" tn ON tn."Id" = e."TenantId"
                      JOIN public."Centros" ce ON ce."TenantId" = e."TenantId" AND ce."Id" = e."CentroId"
                      LEFT JOIN LATERAL (
                          SELECT sa."OcurridoEnUtc", sa."Medio"
                            FROM public."RegistrosAcceso" sa
                           WHERE sa."TenantId" = e."TenantId" AND sa."CentroId" = e."CentroId"
                             AND sa."ContratoAccesoId" = e."ContratoAccesoId"
                             AND sa."TenantOrigenId" = e."TenantOrigenId" AND sa."TrabajadorOrigenId" = e."TrabajadorOrigenId"
                             AND sa."Tipo" <> 'Entrada' AND sa."OcurridoEnUtc" >= e."OcurridoEnUtc"
                             AND NOT EXISTS (SELECT 1 FROM public."RegistrosAcceso" x
                                              WHERE x."TenantId" = e."TenantId" AND x."CentroId" = e."CentroId"
                                                AND x."ContratoAccesoId" = e."ContratoAccesoId"
                                                AND x."TenantOrigenId" = e."TenantOrigenId" AND x."TrabajadorOrigenId" = e."TrabajadorOrigenId"
                                                AND x."Tipo" = 'Entrada'
                                                AND x."OcurridoEnUtc" > e."OcurridoEnUtc" AND x."OcurridoEnUtc" <= sa."OcurridoEnUtc")
                           ORDER BY sa."OcurridoEnUtc", sa."Id"
                           LIMIT 1) s ON true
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
                       AND e."TenantOrigenId" = v_tec
                       AND e."Tipo" = 'Entrada'
                       AND e."OcurridoEnUtc" >= (p_desde::timestamp AT TIME ZONE 'Europe/Madrid')
                       AND e."OcurridoEnUtc" < ((p_hasta + 1)::timestamp AT TIME ZONE 'Europe/Madrid')
                     ORDER BY e."OcurridoEnUtc" DESC, e."Id";
            END;
            $$;
            REVOKE ALL ON FUNCTION public.app_inbound_tec_ingresos(date, date) FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;
            GRANT EXECUTE ON FUNCTION public.app_inbound_tec_ingresos(date, date) TO cae_app_runtime;
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(CreaFuncionIngresosTec);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP FUNCTION IF EXISTS public.app_inbound_tec_ingresos(date, date);");
        }
    }
}
