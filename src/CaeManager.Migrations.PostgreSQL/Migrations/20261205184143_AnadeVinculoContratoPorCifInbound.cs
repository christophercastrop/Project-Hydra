using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>
    /// Vínculo del contrato de acceso con el Tenant TEC por el CIF de su Empresa contratista (decisión de Chris del 2026-12-05,
    /// DN-1 (b), DECISION_LOG «DN-1 Vincular»): <c>app_inbound_vincular_contrato_por_cif(p_contrato, p_version)</c> escribe
    /// <c>ContratosAcceso."TenantContratistaId"</c> sin que el identificador del Tenant TEC llegue a la aplicación. Devuelve solo
    /// uno de cuatro textos: <c>Vinculado</c>, <c>SinCoincidencia</c>, <c>YaVinculado</c> o <c>ConflictoVersion</c>.
    /// <para>
    /// Autoridad que va aquí, porque la aplicación no puede darla: el Tenant TCE y el Usuario salen del contexto firmado, nunca
    /// de un parámetro; la línea Inbound vigente (42501 si no); el contrato tiene que ser del Tenant del contexto y no estar
    /// eliminado (si no, <c>SinCoincidencia</c>, igual que un Id que no existe: no distingue «de otro Tenant» de «no existe»);
    /// y el CIF es el de la Empresa contratista del propio contrato (<c>Empresas."Cif"</c> de su <c>EmpresaContratistaId</c>,
    /// en el mismo Tenant), nunca uno que pase quien llama. La cartera del Gestor CAE (el Cliente empresarial del contrato) y la
    /// capacidad <c>GestionarInbound</c> las comprueba la aplicación antes de llamar (<c>VincularTenantContratistaCommand</c>):
    /// la base no conoce las Asignaciones de Cartera.
    /// </para>
    /// <para>
    /// Comparte con el cotejo de CIF (<c>app_inbound_empresa_por_cif</c>, migración <c>AnadeCotejoCifInbound</c>) los límites,
    /// los candados con las mismas claves (un vínculo y un cotejo del mismo Usuario o del mismo Tenant TCE se esperan entre sí),
    /// la guarda de READ COMMITTED, el criterio de coincidencia (Tenant TEC activo, participante, no suspendido, no de plataforma,
    /// distinto del que pregunta, con exactamente una Empresa propia no eliminada; nunca un DNI o NIE) y la traza en
    /// <c>ConsultasCifInbound</c>: cada vínculo que llega a buscar deja una fila <c>Consultante</c> y, con coincidencia, una
    /// <c>Consultado</c> en el Tenant TEC, y cuenta para los dos límites. No llegan a buscar, ni cuentan ni dejan traza, el
    /// contrato que no es del Tenant, el ya vinculado, el de otra Version y el de una Empresa contratista sin CIF con forma de
    /// identificación fiscal española: ninguno revela nada de otro Tenant.
    /// </para>
    /// <para>
    /// La escritura repite la regla de <c>ContratoAcceso.VincularTenantContratista</c>: una sola vez (el contrato se bloquea con
    /// FOR UPDATE antes de mirar si ya está vinculado; además lo impiden <c>TR_ContratosAcceso_TenantContratistaUnaVez</c> y el
    /// CHECK <c>CK_ContratosAcceso_TenantContratistaAjeno</c>), nunca el propio Tenant, y con la concurrencia optimista de
    /// <c>"Version"</c>, que se renueva como haría <c>ConcurrenciaOptimistaInterceptor</c>. <c>TR_ContratosAcceso_CopiaTenantContratista</c>
    /// copia el vínculo a las participaciones de la Empresa contratista. La fila de auditoría la escribe el adaptador de la
    /// aplicación con su actor, sin el identificador del Tenant TEC. Mismo contrato de función que el cotejo: plpgsql
    /// <c>SECURITY DEFINER</c> con el propietario de las migraciones, <c>search_path</c> fijo, falla cerrada si el propietario no
    /// evita la RLS, <c>EXECUTE</c> solo para <c>cae_app_runtime</c>, y el adaptador la llama fuera de toda transacción para que
    /// un rollback del llamante no borre la traza. Aditiva: la ranura anterior no la conoce.
    /// </para>
    /// </summary>
    public partial class AnadeVinculoContratoPorCifInbound : Migration
    {
        public static string CreaFuncionVincularContratoPorCif { get; } =
            $$"""
            CREATE FUNCTION public.app_inbound_vincular_contrato_por_cif(p_contrato uuid, p_version uuid)
                RETURNS text
                LANGUAGE plpgsql VOLATILE SECURITY DEFINER
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
            DECLARE
                v_tce uuid;
                v_usuario uuid;
                v_ahora timestamp with time zone;
                v_empresa uuid;
                v_vinculado uuid;
                v_version uuid;
                v_cif text;
                v_persona_fisica boolean;
                v_tec uuid;
                v_propias integer := 0;
                v_encontrado boolean;
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles
                                WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                    RAISE EXCEPTION 'El rol % no evita la RLS: el vínculo por CIF no puede ver el CIF de otro Tenant propietario', current_user;
                END IF;
                IF NOT COALESCE(public.app_ctx_valido(), false) OR public.app_ctx_tenant_id() IS NULL OR public.app_ctx_usuario_id() IS NULL THEN
                    RAISE EXCEPTION 'Sin contexto firmado con Tenant y usuario: no se vincula ningún contrato.' USING ERRCODE = '42501';
                END IF;
                v_tce := public.app_ctx_tenant_id();
                v_usuario := public.app_ctx_usuario_id();
                IF NOT EXISTS (SELECT 1 FROM public."ProductosContratados" pc
                                WHERE pc."TenantId" = v_tce AND pc."Linea" = 'Inbound'
                                  AND pc."Estado" = 'Vigente' AND NOT pc."EstaEliminado"
                                  AND pc."VigenteDesdeUtc" <= pg_catalog.clock_timestamp()) THEN
                    RAISE EXCEPTION 'El Tenant del contexto no tiene la línea Inbound vigente: no vincula contratos por CIF.' USING ERRCODE = '42501';
                END IF;
                IF pg_catalog.current_setting('transaction_isolation') <> 'read committed' THEN
                    RAISE EXCEPTION 'El vínculo por CIF solo se ejecuta en READ COMMITTED: con otra instantánea el límite no se cumple.' USING ERRCODE = '25000';
                END IF;

                -- Solo un contrato del Tenant del contexto: el filtro explícito sustituye a la RLS que este propietario evita.
                SELECT c."EmpresaContratistaId", c."TenantContratistaId", c."Version"
                  INTO v_empresa, v_vinculado, v_version
                  FROM public."ContratosAcceso" c
                 WHERE c."Id" = p_contrato AND c."TenantId" = v_tce AND NOT c."EstaEliminado"
                   FOR UPDATE;
                IF NOT FOUND THEN
                    RETURN 'SinCoincidencia';
                END IF;
                IF v_vinculado IS NOT NULL THEN
                    RETURN 'YaVinculado';
                END IF;
                IF p_version IS NULL OR v_version IS DISTINCT FROM p_version THEN
                    RETURN 'ConflictoVersion';
                END IF;

                -- El CIF es el de la Empresa contratista del contrato, ya normalizado por Empresa.FijarCif.
                SELECT e."Cif"::text INTO v_cif
                  FROM public."Empresas" e
                 WHERE e."Id" = v_empresa AND e."TenantId" = v_tce AND NOT e."EstaEliminado";
                IF v_cif IS NULL OR v_cif !~ '^([ABCDEFGHJNPQRSUVW][0123456789]{7}[0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ]|[0123456789]{8}[ABCDEFGHIJKLMNOPQRSTUVWXYZ]|[XYZ][0123456789]{7}[ABCDEFGHIJKLMNOPQRSTUVWXYZ])$' THEN
                    RETURN 'SinCoincidencia';
                END IF;
                v_persona_fisica := v_cif !~ '^[ABCDEFGHJNPQRSUVW]';

                -- Las mismas claves y el mismo orden que el cotejo: los dos comparten los límites.
                PERFORM pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtextextended('app_inbound_empresa_por_cif:usuario:' || v_usuario::text, 0));
                PERFORM pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtextextended('app_inbound_empresa_por_cif:tenant:' || v_tce::text, 0));
                v_ahora := pg_catalog.clock_timestamp();
                IF (SELECT pg_catalog.count(*) FROM public."ConsultasCifInbound" q
                     WHERE q."Papel" = 'Consultante' AND q."UsuarioConsultanteId" = v_usuario
                       AND q."OcurridoEnUtc" > v_ahora - interval '1 hour') >= {{AnadeCotejoCifInbound.LimiteCotejosPorUsuarioHora}}
                   OR (SELECT pg_catalog.count(*) FROM public."ConsultasCifInbound" q
                        WHERE q."TenantId" = v_tce AND q."Papel" = 'Consultante'
                          AND q."OcurridoEnUtc" > v_ahora - interval '24 hours') >= {{AnadeCotejoCifInbound.LimiteCotejosPorTenantDia}} THEN
                    RAISE EXCEPTION 'Límite de cotejos de CIF superado: vuelve a intentarlo más tarde.' USING ERRCODE = '54000';
                END IF;

                IF NOT v_persona_fisica THEN
                    SELECT c."TenantId" INTO v_tec
                      FROM public."CifsPropietarioTenant" c
                      JOIN public."Tenants" t ON t."Id" = c."TenantId"
                     WHERE c."Cif" = v_cif
                       AND t."EsParticipanteTec" AND t."Estado" = 'Activo' AND t."EstadoComercial" <> 'Suspendida'
                       AND NOT t."EsPlataforma" AND t."Id" <> v_tce;
                    IF v_tec IS NOT NULL THEN
                        SELECT pg_catalog.count(*)::integer INTO v_propias
                          FROM public."Empresas" e
                         WHERE e."TenantId" = v_tec AND e."EsPropia" AND NOT e."EstaEliminado";
                    END IF;
                END IF;
                v_encontrado := NOT v_persona_fisica AND v_tec IS NOT NULL AND v_propias = 1;

                INSERT INTO public."ConsultasCifInbound"
                       ("Id", "TenantId", "TenantConsultanteId", "UsuarioConsultanteId", "Cif", "Papel", "Encontrado", "OcurridoEnUtc")
                VALUES (public.app_inbound_nuevo_id(), v_tce, v_tce, v_usuario, v_cif, 'Consultante', v_encontrado, v_ahora);
                IF NOT v_encontrado THEN
                    RETURN 'SinCoincidencia';
                END IF;
                INSERT INTO public."ConsultasCifInbound"
                       ("Id", "TenantId", "TenantConsultanteId", "UsuarioConsultanteId", "Cif", "Papel", "Encontrado", "OcurridoEnUtc")
                VALUES (public.app_inbound_nuevo_id(), v_tec, v_tce, NULL, v_cif, 'Consultado', true, v_ahora);

                UPDATE public."ContratosAcceso" c
                   SET "TenantContratistaId" = v_tec, "Version" = public.app_inbound_nuevo_id()
                 WHERE c."Id" = p_contrato AND c."TenantId" = v_tce AND c."TenantContratistaId" IS NULL AND c."Version" = p_version;
                RETURN 'Vinculado';
            END;
            $$;
            REVOKE ALL ON FUNCTION public.app_inbound_vincular_contrato_por_cif(uuid, uuid) FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;
            GRANT EXECUTE ON FUNCTION public.app_inbound_vincular_contrato_por_cif(uuid, uuid) TO cae_app_runtime;
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(CreaFuncionVincularContratoPorCif);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP FUNCTION IF EXISTS public.app_inbound_vincular_contrato_por_cif(uuid, uuid);");
        }
    }
}
