using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>
    /// IN-44, parte 2b1 (DECISION_LOG 2026-12-02, D1): el vínculo con el Tenant de la Empresa contratista (Tenant TEC) pasa a
    /// existir también en la participación, con la columna <c>ParticipacionesContratoAcceso.TenantContratistaId</c>. Es
    /// aditiva: ningún lector cambia, ni en C# ni en SQL; las funciones <c>app_inbound_*</c> siguen decidiendo por
    /// <c>ContratosAcceso.TenantContratistaId</c>.
    /// <para>
    /// Mientras exista la columna del contrato, la base mantiene esta regla: las participaciones de la Empresa contratista
    /// del contrato (<c>ContratosAcceso.EmpresaContratistaId</c>) llevan el mismo Tenant TEC que el contrato. La mantienen el
    /// relleno de esta migración y dos disparadores, así que también vale para la ranura anterior del relevo azul/verde, que
    /// solo escribe la columna del contrato y da de alta participaciones sin la columna nueva. No hace falta repetir el
    /// relleno después. Las participaciones de otras Empresas contratistas quedan sin vínculo.
    /// </para>
    /// <para>
    /// No cambia la RLS: la tabla sigue con FORCE y <c>aislamiento_tenant</c>. Privilegio nuevo: UPDATE de la columna para
    /// <c>cae_app_runtime</c>, que ya puede vincular el contrato (UPDATE de la tabla entera en <c>ContratosAcceso</c>); lo
    /// necesita el disparador de copia, que no es SECURITY DEFINER. Vincular solo no da lectura: la dan las funciones
    /// <c>app_inbound_*</c>, con la autorización expresa del Tenant TEC.
    /// </para>
    /// </summary>
    public partial class AnadeTenantContratistaAParticipaciones : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "TenantContratistaId",
                table: "ParticipacionesContratoAcceso",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_ParticipacionesContratoAcceso_TenantContratistaAjeno",
                table: "ParticipacionesContratoAcceso",
                sql: "\"TenantContratistaId\" IS NULL OR \"TenantContratistaId\" <> \"TenantId\"");

            // Tres disparadores, plpgsql sin SECURITY DEFINER y con el search_path fijado, como los demás del contrato:
            //   TR_ParticipacionesContratoAcceso_TenantContratistaUnaVez: escrito el vínculo, no cambia ni se vacía, para
            //     ningún rol. Mismo motivo que TR_ContratosAcceso_TenantContratistaUnaVez: cambiarlo redirigiría en silencio
            //     la lectura que autorizó el Tenant TEC.
            //   TR_ContratosAcceso_CopiaTenantContratista (AFTER UPDATE OF "TenantContratistaId"): al vincular el contrato,
            //     copia el Tenant TEC a las participaciones de su Empresa contratista que aún no lo tienen. Si alguna ya
            //     tiene otro, rechaza el vínculo del contrato (falla cerrado): contrato y participación no pueden nombrar
            //     Tenants distintos para la misma Empresa contratista.
            //   TR_ParticipacionesContratoAcceso_HeredaTenantContratista (BEFORE INSERT, solo sin vínculo): una participación
            //     de la Empresa contratista del contrato nace con el Tenant TEC del contrato. Bloquea el contrato con FOR
            //     SHARE para que un vínculo simultáneo espere y la copia vea esta fila; FOR SHARE pide UPDATE sobre alguna
            //     columna de ContratosAcceso, que el runtime tiene.
            // Los dos últimos leen y escriben con los permisos y la RLS de quien ejecuta: dentro de su Tenant.
            migrationBuilder.Sql("""
                GRANT UPDATE ("TenantContratistaId") ON TABLE public."ParticipacionesContratoAcceso" TO cae_app_runtime;

                CREATE FUNCTION public.participacion_contrato_acceso_tenant_contratista_una_vez() RETURNS trigger
                    LANGUAGE plpgsql
                    SET search_path TO 'pg_catalog', 'pg_temp'
                    AS $$
                BEGIN
                    RAISE EXCEPTION 'La participación % ya está vinculada con el Tenant de la Empresa contratista: el vínculo no cambia ni se vacía.', OLD."Id"
                        USING ERRCODE = 'check_violation', CONSTRAINT = 'TR_ParticipacionesContratoAcceso_TenantContratistaUnaVez';
                END;
                $$;

                CREATE TRIGGER "TR_ParticipacionesContratoAcceso_TenantContratistaUnaVez"
                    BEFORE UPDATE OF "TenantContratistaId" ON public."ParticipacionesContratoAcceso"
                    FOR EACH ROW
                    WHEN (OLD."TenantContratistaId" IS NOT NULL AND NEW."TenantContratistaId" IS DISTINCT FROM OLD."TenantContratistaId")
                    EXECUTE FUNCTION public.participacion_contrato_acceso_tenant_contratista_una_vez();

                CREATE FUNCTION public.contrato_acceso_copia_tenant_contratista() RETURNS trigger
                    LANGUAGE plpgsql
                    SET search_path TO 'pg_catalog', 'pg_temp'
                    AS $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM public."ParticipacionesContratoAcceso" p
                                WHERE p."TenantId" = NEW."TenantId" AND p."ContratoAccesoId" = NEW."Id"
                                  AND p."EmpresaContratistaId" = NEW."EmpresaContratistaId"
                                  AND p."TenantContratistaId" IS NOT NULL
                                  AND p."TenantContratistaId" <> NEW."TenantContratistaId") THEN
                        RAISE EXCEPTION 'El contrato de acceso % no se vincula con un Tenant distinto del que ya tiene una participación de su Empresa contratista.', NEW."Id"
                            USING ERRCODE = 'check_violation', CONSTRAINT = 'TR_ContratosAcceso_CopiaTenantContratista';
                    END IF;
                    UPDATE public."ParticipacionesContratoAcceso" p
                       SET "TenantContratistaId" = NEW."TenantContratistaId"
                     WHERE p."TenantId" = NEW."TenantId" AND p."ContratoAccesoId" = NEW."Id"
                       AND p."EmpresaContratistaId" = NEW."EmpresaContratistaId"
                       AND p."TenantContratistaId" IS NULL;
                    RETURN NULL;
                END;
                $$;

                CREATE TRIGGER "TR_ContratosAcceso_CopiaTenantContratista"
                    AFTER UPDATE OF "TenantContratistaId" ON public."ContratosAcceso"
                    FOR EACH ROW
                    WHEN (NEW."TenantContratistaId" IS NOT NULL AND NEW."TenantContratistaId" IS DISTINCT FROM OLD."TenantContratistaId")
                    EXECUTE FUNCTION public.contrato_acceso_copia_tenant_contratista();

                CREATE FUNCTION public.participacion_contrato_acceso_hereda_tenant_contratista() RETURNS trigger
                    LANGUAGE plpgsql
                    SET search_path TO 'pg_catalog', 'pg_temp'
                    AS $$
                BEGIN
                    SELECT c."TenantContratistaId" INTO NEW."TenantContratistaId"
                      FROM public."ContratosAcceso" c
                     WHERE c."TenantId" = NEW."TenantId" AND c."Id" = NEW."ContratoAccesoId"
                       AND c."EmpresaContratistaId" = NEW."EmpresaContratistaId"
                       FOR SHARE;
                    RETURN NEW;
                END;
                $$;

                CREATE TRIGGER "TR_ParticipacionesContratoAcceso_HeredaTenantContratista"
                    BEFORE INSERT ON public."ParticipacionesContratoAcceso"
                    FOR EACH ROW
                    WHEN (NEW."TenantContratistaId" IS NULL)
                    EXECUTE FUNCTION public.participacion_contrato_acceso_hereda_tenant_contratista();
                """);

            // Relleno: las participaciones de la Empresa contratista de cada contrato ya vinculado toman su Tenant TEC. Son
            // filas de todos los Tenants bajo FORCE ROW LEVEL SECURITY.
            // SECURITY: sin la guarda, un migrador que no salte la RLS no vería ninguna y la migración pasaría sin relleno.
            migrationBuilder.Sql("""
                DO $$
                BEGIN
                    IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                        RAISE EXCEPTION 'AnadeTenantContratistaAParticipaciones necesita un migrador superusuario o con BYPASSRLS';
                    END IF;
                END
                $$;

                UPDATE public."ParticipacionesContratoAcceso" p
                   SET "TenantContratistaId" = c."TenantContratistaId"
                  FROM public."ContratosAcceso" c
                 WHERE p."TenantId" = c."TenantId" AND p."ContratoAccesoId" = c."Id"
                   AND p."EmpresaContratistaId" = c."EmpresaContratistaId"
                   AND c."TenantContratistaId" IS NOT NULL
                   AND p."TenantContratistaId" IS NULL;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Los disparadores se quitan antes que la columna que vigilan; el privilegio de columna cae con ella.
            migrationBuilder.Sql("""
                DROP TRIGGER "TR_ParticipacionesContratoAcceso_HeredaTenantContratista" ON public."ParticipacionesContratoAcceso";
                DROP FUNCTION public.participacion_contrato_acceso_hereda_tenant_contratista();
                DROP TRIGGER "TR_ContratosAcceso_CopiaTenantContratista" ON public."ContratosAcceso";
                DROP FUNCTION public.contrato_acceso_copia_tenant_contratista();
                DROP TRIGGER "TR_ParticipacionesContratoAcceso_TenantContratistaUnaVez" ON public."ParticipacionesContratoAcceso";
                DROP FUNCTION public.participacion_contrato_acceso_tenant_contratista_una_vez();
                """);

            migrationBuilder.DropCheckConstraint(
                name: "CK_ParticipacionesContratoAcceso_TenantContratistaAjeno",
                table: "ParticipacionesContratoAcceso");

            migrationBuilder.DropColumn(
                name: "TenantContratistaId",
                table: "ParticipacionesContratoAcceso");
        }
    }
}
