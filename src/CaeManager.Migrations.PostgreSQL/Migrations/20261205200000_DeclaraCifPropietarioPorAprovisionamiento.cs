using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>
    /// DN-1, escritor del CIF del Tenant propietario (decisión de Chris del 2026-12-05, opción 1, DECISION_LOG de Negocio):
    /// el Actor de Plataforma TALVEG declara el CIF al marcar el Tenant como participante TEC
    /// (<c>MarcarTenantComoParticipanteTecCommand</c>), y el handler, por ser un comando de aprovisionamiento, escribe como
    /// <c>cae_app_aprovisionamiento</c>. Hasta aquí <c>CifsPropietarioTenant</c> estaba cerrada a los tres roles de la
    /// aplicación (<c>AnadeSolicitudesAltaYCifPropietario</c>: RLS con FORCE, sin políticas y REVOKE ALL), sin ningún escritor.
    /// <para>
    /// <c>GRANT INSERT</c> solo a <c>cae_app_aprovisionamiento</c>, sin SELECT, UPDATE ni DELETE: declarar es insertar, y la
    /// unicidad (un CIF por Tenant propietario, DM-5, y una fila por Tenant) la imponen el índice único de <c>Cif</c> y la
    /// clave primaria, cuyo 23505 traduce el comando; no hace falta leer. El INSERT de EF no lleva RETURNING (la clave la
    /// pone el dominio y no hay columnas generadas), así que tampoco necesita SELECT. <c>cae_app_runtime</c> y
    /// <c>cae_app_soporte</c> siguen sin ningún privilegio.
    /// </para>
    /// <para>
    /// <c>aprovisionamiento_declara_cif_del_tenant</c>, política PERMISIVA de INSERT solo para
    /// <c>cae_app_aprovisionamiento</c>, y la única de la tabla: solo admite la fila cuyo <c>TenantId</c> es el Tenant del
    /// contexto firmado (<c>app_ctx_tenant_id()</c>), que en un comando de aprovisionamiento es el objetivo de la Sesión
    /// Privilegiada. Con FORCE y sin otra política, cualquier otro rol y cualquier otra operación siguen sin ver ni escribir
    /// ninguna fila; sin contexto firmado, <c>app_ctx_tenant_id()</c> es NULL y la comparación no deja pasar nada. Cubre el
    /// hueco que el GRANT por columna de la marca de Tenant TEC participante en <c>Tenants</c> no cubre (ese no limita por fila): el CIF solo
    /// entra en el Tenant de la elevación.
    /// </para>
    /// <para>
    /// Sin relleno: los Tenants existentes siguen sin CIF hasta que el Actor de Plataforma TALVEG lo declare con el comando.
    /// Las funciones SECURITY DEFINER que leen la tabla (el cotejo de CIF Inbound y la comprobación de CIF ocupado del alta)
    /// no cambian.
    /// </para>
    /// <para>
    /// Compatible con la ranura anterior durante el relevo: solo añade un privilegio a un rol y una política que solo admite a
    /// ese rol. La ranura anterior no escribe la tabla y su runtime conserva los mismos privilegios. El Down retira el
    /// privilegio antes que la política, para que nunca haya escritura sin la restricción de fila; las filas declaradas se
    /// quedan, y borrarlas es una decisión que no toma la migración.
    /// </para>
    /// </summary>
    public partial class DeclaraCifPropietarioPorAprovisionamiento : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // La política va antes que el privilegio: nunca hay un instante en que el rol pueda insertar sin la restricción.
            migrationBuilder.Sql(
                """
                CREATE POLICY aprovisionamiento_declara_cif_del_tenant ON public."CifsPropietarioTenant"
                    AS PERMISSIVE FOR INSERT TO cae_app_aprovisionamiento
                    WITH CHECK ("TenantId" = (SELECT public.app_ctx_tenant_id()));
                GRANT INSERT ON TABLE public."CifsPropietarioTenant" TO cae_app_aprovisionamiento;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                REVOKE INSERT ON TABLE public."CifsPropietarioTenant" FROM cae_app_aprovisionamiento;
                DROP POLICY IF EXISTS aprovisionamiento_declara_cif_del_tenant ON public."CifsPropietarioTenant";
                """);
        }
    }
}
