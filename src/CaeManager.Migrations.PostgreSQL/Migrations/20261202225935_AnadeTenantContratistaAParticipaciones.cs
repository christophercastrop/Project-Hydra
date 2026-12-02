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
    /// Mientras exista la columna del contrato y no haya un comando que vincule cada participación, la base impone esta
    /// regla: una participación de la Empresa contratista del contrato (<c>ContratosAcceso.EmpresaContratistaId</c>) lleva
    /// el mismo Tenant TEC que el contrato, y una participación de otra Empresa contratista no lleva ninguno. La imponen el
    /// relleno de esta migración y dos disparadores, así que también vale para la ranura anterior del relevo azul/verde, que
    /// solo escribe la columna del contrato y da de alta participaciones sin la columna nueva. No hace falta repetir el
    /// relleno después. La migración que traiga el vínculo por participación tendrá que relajar la regla.
    /// </para>
    /// <para>
    /// No cambia la RLS: la tabla sigue con FORCE y <c>aislamiento_tenant</c>. Privilegio nuevo: UPDATE de la columna para
    /// <c>cae_app_runtime</c>, que necesita el disparador de copia porque no es SECURITY DEFINER. Con la regla de arriba, ese
    /// privilegio solo sirve para escribir el valor que ya tiene el contrato. Vincular solo no da lectura: la dan las
    /// funciones <c>app_inbound_*</c>, con la autorización expresa del Tenant TEC.
    /// </para>
    /// <para>
    /// Residuales declarados:
    /// la regla da por hecho que <c>ContratosAcceso.EmpresaContratistaId</c> no cambia tras el alta. Ningún comando la cambia,
    /// pero el runtime tiene UPDATE de toda la tabla desde antes de esta migración: si la cambiara por SQL directo, las
    /// participaciones de la Empresa anterior conservarían su vínculo y el runtime podría copiar a mano el del contrato a las
    /// de la Empresa nueva, con lo que dos Empresas contratistas nombrarían el mismo Tenant TEC. La migración que pase los
    /// lectores a la participación tiene que contar con ello.
    /// El FOR SHARE del disparador solo se toma para una participación de la Empresa contratista del contrato. Dos altas
    /// simultáneas de esa misma Empresa en un contrato (que el índice único de una activa ya enfrenta) pueden acabar en un
    /// interbloqueo que PostgreSQL detecta (40P01) en vez de en un conflicto de concurrencia optimista: el comando que llame a
    /// <c>ContratoAcceso.AnadirParticipacion</c> tendrá que traducirlo. Las altas de otras Empresas contratistas no toman
    /// ese bloqueo.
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

            // Dos disparadores, plpgsql sin SECURITY DEFINER y con el search_path fijado, como los demás del contrato. Leen y
            // escriben con los permisos y la RLS de quien ejecuta: dentro de su Tenant.
            //   TR_ParticipacionesContratoAcceso_TenantContratista (BEFORE INSERT OR UPDATE OF "TenantContratistaId", sin
            //     WHEN, para cualquier rol):
            //       1. Una sola vez: escrito el vínculo, no cambia ni se vacía. Mismo motivo que
            //          TR_ContratosAcceso_TenantContratistaUnaVez: cambiarlo redirigiría en silencio la lectura que autorizó
            //          el Tenant TEC.
            //       2. El valor es el del contrato. Si la participación es de la Empresa contratista del contrato, nace con
            //          el Tenant TEC del contrato cuando llega sin él, y cualquier otro valor se rechaza, también cuando el
            //          contrato aún no está vinculado. Si es de otra Empresa contratista, solo admite NULL.
            //     Bloquea el contrato con FOR SHARE: un vínculo simultáneo del contrato espera a esta fila y su copia la ve,
            //     y esta fila espera a un vínculo en curso y lee su valor. FOR SHARE pide UPDATE sobre alguna columna de
            //     ContratosAcceso, que tienen todos los roles que insertan participaciones.
            //   TR_ContratosAcceso_CopiaTenantContratista (AFTER UPDATE OF "TenantContratistaId"): al vincular el contrato,
            //     copia el Tenant TEC a las participaciones de su Empresa contratista. El disparador de arriba deja pasar la
            //     copia porque el contrato ya tiene ese valor.
            migrationBuilder.Sql("""
                GRANT UPDATE ("TenantContratistaId") ON TABLE public."ParticipacionesContratoAcceso" TO cae_app_runtime;

                CREATE FUNCTION public.participacion_contrato_acceso_tenant_contratista() RETURNS trigger
                    LANGUAGE plpgsql
                    SET search_path TO 'pg_catalog', 'pg_temp'
                    AS $$
                DECLARE
                    v_del_contrato uuid;
                BEGIN
                    IF TG_OP = 'UPDATE' THEN
                        IF OLD."TenantContratistaId" IS NOT NULL AND NEW."TenantContratistaId" IS DISTINCT FROM OLD."TenantContratistaId" THEN
                            RAISE EXCEPTION 'La participación % ya está vinculada con el Tenant de la Empresa contratista: el vínculo no cambia ni se vacía.', OLD."Id"
                                USING ERRCODE = 'check_violation', CONSTRAINT = 'TR_ParticipacionesContratoAcceso_TenantContratistaUnaVez';
                        END IF;
                        IF NEW."TenantContratistaId" IS NOT DISTINCT FROM OLD."TenantContratistaId" THEN
                            RETURN NEW;
                        END IF;
                    END IF;

                    SELECT c."TenantContratistaId" INTO v_del_contrato
                      FROM public."ContratosAcceso" c
                     WHERE c."TenantId" = NEW."TenantId" AND c."Id" = NEW."ContratoAccesoId"
                       AND c."EmpresaContratistaId" = NEW."EmpresaContratistaId"
                       FOR SHARE;

                    IF NOT FOUND THEN
                        IF NEW."TenantContratistaId" IS NOT NULL THEN
                            RAISE EXCEPTION 'La participación % no es de la Empresa contratista de su contrato de acceso: todavía no admite vínculo con un Tenant.', NEW."Id"
                                USING ERRCODE = 'check_violation', CONSTRAINT = 'TR_ParticipacionesContratoAcceso_TenantContratistaDelContrato';
                        END IF;
                        RETURN NEW;
                    END IF;

                    IF NEW."TenantContratistaId" IS NULL THEN
                        NEW."TenantContratistaId" := v_del_contrato;
                    ELSIF NEW."TenantContratistaId" IS DISTINCT FROM v_del_contrato THEN
                        RAISE EXCEPTION 'La participación % solo se vincula con el Tenant de la Empresa contratista que tiene su contrato de acceso.', NEW."Id"
                            USING ERRCODE = 'check_violation', CONSTRAINT = 'TR_ParticipacionesContratoAcceso_TenantContratistaDelContrato';
                    END IF;
                    RETURN NEW;
                END;
                $$;

                CREATE TRIGGER "TR_ParticipacionesContratoAcceso_TenantContratista"
                    BEFORE INSERT OR UPDATE OF "TenantContratistaId" ON public."ParticipacionesContratoAcceso"
                    FOR EACH ROW
                    EXECUTE FUNCTION public.participacion_contrato_acceso_tenant_contratista();

                CREATE FUNCTION public.contrato_acceso_copia_tenant_contratista() RETURNS trigger
                    LANGUAGE plpgsql
                    SET search_path TO 'pg_catalog', 'pg_temp'
                    AS $$
                BEGIN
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
                """);

            // Relleno: las participaciones de la Empresa contratista de cada contrato ya vinculado toman su Tenant TEC,
            // también las retiradas, anuladas y eliminadas. Son filas de todos los Tenants bajo FORCE ROW LEVEL SECURITY.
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
                DROP TRIGGER "TR_ContratosAcceso_CopiaTenantContratista" ON public."ContratosAcceso";
                DROP FUNCTION public.contrato_acceso_copia_tenant_contratista();
                DROP TRIGGER "TR_ParticipacionesContratoAcceso_TenantContratista" ON public."ParticipacionesContratoAcceso";
                DROP FUNCTION public.participacion_contrato_acceso_tenant_contratista();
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
