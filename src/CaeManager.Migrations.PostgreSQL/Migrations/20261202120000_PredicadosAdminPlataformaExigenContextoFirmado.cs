using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations;

/// <summary>
/// Cierra los tres predicados de Actor de Plataforma TALVEG que seguían respondiendo sin contexto firmado:
/// <c>app_es_admin_plataforma(usuario)</c>, <c>app_es_admin_plataforma_global(usuario)</c> y
/// <c>app_es_admin_plataforma_sobre(usuario, tenant)</c>. Son <c>SECURITY DEFINER</c>, leen
/// <c>ConcesionesPrivilegio</c> y <c>TenantsAlcanzadosPorConcesion</c> como el propietario y tienen EXECUTE para
/// <c>cae_app_runtime</c>: con solo la credencial SQL del runtime, un <c>SELECT</c> directo decía si cualquier
/// cuenta administra la plataforma, con alcance global o sobre un Tenant concreto (ASVS 4.0.3 V4.1.3 y V4.2.1).
/// Decisión de Chris del 2026-11-11 (auditoría Codex 2026-11-02, punto 1, opción b): devuelven <c>false</c> sin
/// firma. Los otros dos predicados de esa decisión se cerraron en
/// <c>CierraFuncionesDeAdministradorAlTenantDelContexto</c>.
///
/// <para>
/// El EXECUTE no se puede retirar: las políticas que los usan se evalúan con los privilegios de quien consulta. Por
/// eso el cierre va dentro de la función, con un valor fijo en vez de un error, como en aquella migración: las
/// políticas los evalúan fila a fila y un error rompería la consulta en lugar de negarla. El valor fijo es para la
/// conexión sin token (<c>app.contexto</c> vacío). Un token presente pero inválido (formato, clave retirada, otra
/// conexión o caducado) hace que <c>app_contexto_validado</c> lance <c>42501</c>, como ya pasaba en toda política
/// que calcula <c>app_ctx_usuario_id()</c>: también falla cerrado.
/// </para>
///
/// <para>
/// Ningún llamador legítimo pierde la respuesta. Todas las políticas y funciones que los usan pasan
/// <c>app_ctx_usuario_id()</c>, que sin contexto firmado ya es NULL y ya daba <c>false</c>.
/// <c>app_actor_plataforma_que_exporta</c> pasa una cuenta que no es la de la sesión, pero antes exige el contexto
/// firmado con <c>app_exigir_contexto_firmado</c>. Queda exenta, como en esa guardia, la sesión cuyo
/// <c>session_user</c> ya evita RLS (arranque, siembra y backfill como propietario), que no gana nada con el
/// predicado porque lee la tabla directamente. Se mira <c>session_user</c> y no <c>current_user</c>: dentro de una
/// definidora <c>current_user</c> es el propietario y eximiría a todos.
/// </para>
///
/// <para>
/// Coste: cada llamada consulta <c>pg_roles</c> y valida el contexto (<c>app_contexto_validado</c>, un HMAC sin
/// memorizar). Las lecturas de incidentes, contactos de seguridad y envíos de aviso, y las escrituras de
/// subencargados, lo evalúan una vez por consulta (<c>InitPlan</c>). Lo evalúan por fila las políticas de <c>ConcesionesPrivilegio</c>,
/// <c>TenantsAlcanzadosPorConcesion</c> (una vez por Tenant de la concesión), <c>OrdenMenuLateral</c> (una fila) y
/// <c>solo_el_actor_de_plataforma_avisa</c> de <c>AvisosCambioSubencargado</c> (una vez por destinatario del aviso).
/// El coste por llamada lo acota en CI <c>OraculosTransversalesBajoRuntimeTests</c>.
/// </para>
///
/// <para>
/// Expand/contract: la firma, el propietario, <c>SECURITY DEFINER</c>, el <c>search_path</c> y los permisos no
/// cambian (<c>CREATE OR REPLACE</c> conserva la ACL). La versión anterior de la aplicación ya firma toda conexión,
/// así que sigue funcionando mientras el migrador corre. El Down restaura el cuerpo de la línea base.
/// </para>
/// </summary>
public partial class PredicadosAdminPlataformaExigenContextoFirmado : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE OR REPLACE FUNCTION public.app_es_admin_plataforma(usuario uuid) RETURNS boolean
                LANGUAGE sql STABLE SECURITY DEFINER
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
              SELECT CASE
                WHEN EXISTS (SELECT 1 FROM pg_catalog.pg_roles
                              WHERE rolname = session_user AND (rolsuper OR rolbypassrls))
                  OR COALESCE(public.app_ctx_valido(), false)
                THEN EXISTS (SELECT 1 FROM public."ConcesionesPrivilegio" c
                  WHERE c."UsuarioPlataformaId" = usuario AND c."Capacidad" = 'AdminPlataforma'
                    AND c."Estado" = 'Vigente' AND c."VigenciaDesde" <= now()
                    AND (c."VigenciaHasta" IS NULL OR now() < c."VigenciaHasta"))
                ELSE false
              END;
            $$;

            CREATE OR REPLACE FUNCTION public.app_es_admin_plataforma_global(usuario uuid) RETURNS boolean
                LANGUAGE sql STABLE SECURITY DEFINER
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
              SELECT CASE
                WHEN EXISTS (SELECT 1 FROM pg_catalog.pg_roles
                              WHERE rolname = session_user AND (rolsuper OR rolbypassrls))
                  OR COALESCE(public.app_ctx_valido(), false)
                THEN EXISTS (SELECT 1 FROM public."ConcesionesPrivilegio" c
                  WHERE c."UsuarioPlataformaId" = usuario AND c."Capacidad" = 'AdminPlataforma'
                    AND c."EsAlcanceGlobal"
                    AND c."Estado" = 'Vigente' AND c."VigenciaDesde" <= now()
                    AND (c."VigenciaHasta" IS NULL OR now() < c."VigenciaHasta"))
                ELSE false
              END;
            $$;

            CREATE OR REPLACE FUNCTION public.app_es_admin_plataforma_sobre(usuario uuid, tenant uuid) RETURNS boolean
                LANGUAGE sql STABLE SECURITY DEFINER
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
              SELECT CASE
                WHEN EXISTS (SELECT 1 FROM pg_catalog.pg_roles
                              WHERE rolname = session_user AND (rolsuper OR rolbypassrls))
                  OR COALESCE(public.app_ctx_valido(), false)
                THEN EXISTS (SELECT 1 FROM public."ConcesionesPrivilegio" c
                  WHERE c."UsuarioPlataformaId" = usuario AND c."Capacidad" = 'AdminPlataforma'
                    AND c."Estado" = 'Vigente' AND c."VigenciaDesde" <= now()
                    AND (c."VigenciaHasta" IS NULL OR now() < c."VigenciaHasta")
                    AND (c."EsAlcanceGlobal" OR EXISTS (SELECT 1 FROM public."TenantsAlcanzadosPorConcesion" t
                         WHERE t."ConcesionPrivilegioId" = c."Id" AND t."TenantId" = tenant)))
                ELSE false
              END;
            $$;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE OR REPLACE FUNCTION public.app_es_admin_plataforma(usuario uuid) RETURNS boolean
                LANGUAGE sql STABLE SECURITY DEFINER
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
              SELECT EXISTS (SELECT 1 FROM public."ConcesionesPrivilegio" c
                WHERE c."UsuarioPlataformaId" = usuario AND c."Capacidad" = 'AdminPlataforma'
                  AND c."Estado" = 'Vigente' AND c."VigenciaDesde" <= now()
                  AND (c."VigenciaHasta" IS NULL OR now() < c."VigenciaHasta"));
            $$;

            CREATE OR REPLACE FUNCTION public.app_es_admin_plataforma_global(usuario uuid) RETURNS boolean
                LANGUAGE sql STABLE SECURITY DEFINER
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
              SELECT EXISTS (SELECT 1 FROM public."ConcesionesPrivilegio" c
                WHERE c."UsuarioPlataformaId" = usuario AND c."Capacidad" = 'AdminPlataforma'
                  AND c."EsAlcanceGlobal"
                  AND c."Estado" = 'Vigente' AND c."VigenciaDesde" <= now()
                  AND (c."VigenciaHasta" IS NULL OR now() < c."VigenciaHasta"));
            $$;

            CREATE OR REPLACE FUNCTION public.app_es_admin_plataforma_sobre(usuario uuid, tenant uuid) RETURNS boolean
                LANGUAGE sql STABLE SECURITY DEFINER
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
              SELECT EXISTS (SELECT 1 FROM public."ConcesionesPrivilegio" c
                WHERE c."UsuarioPlataformaId" = usuario AND c."Capacidad" = 'AdminPlataforma'
                  AND c."Estado" = 'Vigente' AND c."VigenciaDesde" <= now()
                  AND (c."VigenciaHasta" IS NULL OR now() < c."VigenciaHasta")
                  AND (c."EsAlcanceGlobal" OR EXISTS (SELECT 1 FROM public."TenantsAlcanzadosPorConcesion" t
                       WHERE t."ConcesionPrivilegioId" = c."Id" AND t."TenantId" = tenant)));
            $$;
            """);
    }
}
