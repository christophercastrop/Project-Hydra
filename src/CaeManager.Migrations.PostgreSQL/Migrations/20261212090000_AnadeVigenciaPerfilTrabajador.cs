using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>
    /// IN-43b, PR 2b-1 (P-6 y D-1, DECISION_LOG del 2026-12-05 y del 2026-12-08): el perfil del Trabajador pasa a tener versiones
    /// con su día de inicio, en la misma tabla, con una clave única por Trabajador y día. La primera declaración vale desde hoy;
    /// un cambio, desde mañana; dos cambios el mismo día sustituyen la versión de mañana.
    /// <list type="bullet">
    /// <item><b>Datos.</b> <c>VigenteDesde</c> llega con el valor por defecto de hoy (Europe/Madrid), que PostgreSQL evalúa una
    /// vez al añadir la columna: cada perfil existente queda como versión vigente desde el día de la migración, porque la tabla
    /// no guarda su fecha de alta.</item>
    /// <item><b>Una versión ya empezada no cambia</b> (<see cref="VersionEmpezadaNoCambia"/>): el disparador rechaza
    /// el UPDATE de una versión empezada o el cambio de su día o Trabajador. Una versión sucesora solo se puede insertar
    /// con fecha posterior al día en curso. La primera puede valer desde hoy. El disparador usa <c>clock_timestamp()</c>
    /// en Europe/Madrid para aplicar el día real del INSERT o UPDATE aunque la transacción empezara el día anterior.</item>
    /// <item><b>Lectura entre Tenants.</b> <c>app_inbound_perfiles_del_contrato</c> devuelve, por Trabajador, la versión de
    /// inicio más reciente que no pasa de hoy (<see cref="PerfilesDelContratoVigente"/>). Nada más cambia: guardias,
    /// condición de X-1 y C4, traza, READ COMMITTED y la ausencia de <c>EXECUTE</c> para los roles de aplicación.
    /// <c>app_inbound_trabajadores_con_perfil_del_contrato</c> (lectura y señal) aplica el mismo corte por día
    /// (<see cref="TrabajadoresConPerfilVigente"/>): un Trabajador cuya única versión empieza mañana no entra en la señal,
    /// porque tampoco en la lectura.</item>
    /// <item><b>RLS y purga.</b> Mismas filas, misma tabla: la política <c>aislamiento_tenant</c>, los privilegios y la purga
    /// por anonimización (que borra por Trabajador) alcanzan a todas las versiones.</item>
    /// </list>
    /// <para>
    /// <b>Ranura anterior del relevo azul/verde.</b> No se borra ni se renombra nada. Su alta, sin <c>VigenteDesde</c>, toma
    /// hoy; su cambio actualiza la fila que lee primero: si es la versión de mañana, la sustituye, como P-6; si es una ya
    /// empezada, el disparador lo rechaza y esa declaración falla en vez de reescribir días vividos. <b>Down</b> restaura las
    /// dos funciones anteriores, quita el disparador y vuelve a la clave única por Trabajador, que falla si algún Trabajador ya tiene
    /// dos versiones: no borra versiones.
    /// </para>
    /// </summary>
    public partial class AnadeVigenciaPerfilTrabajador : Migration
    {
        public static readonly string VersionEmpezadaNoCambia =
            """
            CREATE FUNCTION public.perfil_trabajador_version_empezada_no_cambia() RETURNS trigger
                LANGUAGE plpgsql
                SECURITY INVOKER
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
            DECLARE
                v_hoy date := (pg_catalog.clock_timestamp() AT TIME ZONE 'Europe/Madrid')::date;
            BEGIN
                IF (CASE WHEN TG_OP = 'INSERT' THEN
                       NEW."VigenteDesde" <= v_hoy AND EXISTS (
                           SELECT 1 FROM public."PerfilesTrabajador" p
                            WHERE p."TenantId" = NEW."TenantId" AND p."TrabajadorId" = NEW."TrabajadorId"
                       )
                   ELSE
                       OLD."VigenteDesde" <= v_hoy
                       OR NEW."VigenteDesde" IS DISTINCT FROM OLD."VigenteDesde"
                       OR NEW."TrabajadorId" IS DISTINCT FROM OLD."TrabajadorId"
                   END) THEN
                    RAISE EXCEPTION 'Una versión del perfil ya empezada no cambia (D-1): un cambio vale desde mañana.'
                        USING ERRCODE = 'check_violation', CONSTRAINT = 'TR_PerfilesTrabajador_VersionEmpezadaNoCambia';
                END IF;

                RETURN NEW;
            END;
            $$;

            CREATE TRIGGER "TR_PerfilesTrabajador_VersionEmpezadaNoCambia"
                BEFORE INSERT OR UPDATE ON public."PerfilesTrabajador"
                FOR EACH ROW EXECUTE FUNCTION public.perfil_trabajador_version_empezada_no_cambia();
            """.ReplaceLineEndings("\n");

        public const string QuitaVersionEmpezadaNoCambia =
            """
            DROP TRIGGER "TR_PerfilesTrabajador_VersionEmpezadaNoCambia" ON public."PerfilesTrabajador";
            DROP FUNCTION public.perfil_trabajador_version_empezada_no_cambia();
            """;

        /// <summary>La función de <see cref="AnadeLecturaPerfilesDelContratoInbound"/>, tal cual, como <c>CREATE OR REPLACE</c>.</summary>
        public static string PerfilesDelContratoAnterior =>
            UnaSolaVez(AnadeLecturaPerfilesDelContratoInbound.PerfilesDelContrato,
                "CREATE FUNCTION public.app_inbound_perfiles_del_contrato(", "CREATE OR REPLACE FUNCTION public.app_inbound_perfiles_del_contrato(");

        /// <summary>
        /// La anterior con tres cambios: una fila por Trabajador (<c>DISTINCT ON</c>), solo versiones que empiezan hoy o antes, y
        /// de ellas la de inicio más reciente. El <c>REVOKE</c> final se repite tal cual: ningún rol de aplicación la ejecuta.
        /// </summary>
        public static string PerfilesDelContratoVigente =>
            UnaSolaVez(
                UnaSolaVez(
                    UnaSolaVez(PerfilesDelContratoAnterior,
                        "SELECT p.\"TrabajadorId\", p.\"CodigoPuesto\"::text",
                        "SELECT DISTINCT ON (p.\"TrabajadorId\") p.\"TrabajadorId\", p.\"CodigoPuesto\"::text"),
                    "WHERE p.\"TenantId\" = v_lec.tenant_contratista",
                    "WHERE p.\"TenantId\" = v_lec.tenant_contratista\n                       AND p.\"VigenteDesde\" <= v_hoy"),
                "ORDER BY p.\"TrabajadorId\";",
                "ORDER BY p.\"TrabajadorId\", p.\"VigenteDesde\" DESC;");

        /// <summary>La auxiliar de <see cref="AnadeLecturaPerfilesDelContratoInbound"/>, tal cual, como <c>CREATE OR REPLACE</c>.</summary>
        public static string TrabajadoresConPerfilAnterior =>
            UnaSolaVez(AnadeLecturaPerfilesDelContratoInbound.TrabajadoresConPerfilDelContrato,
                "CREATE FUNCTION public.app_inbound_trabajadores_con_perfil_del_contrato(",
                "CREATE OR REPLACE FUNCTION public.app_inbound_trabajadores_con_perfil_del_contrato(");

        /// <summary>
        /// La anterior con un corte: solo cuenta una versión que empieza hoy o antes, el mismo que la lectura. Sin él, un
        /// Trabajador cuya única versión empieza mañana entraría en la señal y no en la lectura. El día es el de <c>now()</c>,
        /// como el <c>v_hoy</c> de sus dos llamantes, que es el mismo en toda la transacción. Misma firma y privilegios.
        /// </summary>
        public static string TrabajadoresConPerfilVigente =>
            UnaSolaVez(TrabajadoresConPerfilAnterior,
                "WHERE p.\"TenantId\" = p_tenant\n",
                "WHERE p.\"TenantId\" = p_tenant\n                 AND p.\"VigenteDesde\" <= (pg_catalog.now() AT TIME ZONE 'Europe/Madrid')::date\n");

        private static string UnaSolaVez(string texto, string anterior, string nuevo)
        {
            var primera = texto.IndexOf(anterior, StringComparison.Ordinal);
            if (primera < 0 || texto.IndexOf(anterior, primera + anterior.Length, StringComparison.Ordinal) >= 0)
                throw new InvalidOperationException($"Se esperaba una sola aparición de «{anterior}».");
            return texto.Remove(primera, anterior.Length).Insert(primera, nuevo);
        }

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateOnly>(
                name: "VigenteDesde",
                table: "PerfilesTrabajador",
                type: "date",
                nullable: false,
                defaultValueSql: "(now() AT TIME ZONE 'Europe/Madrid')::date");

            migrationBuilder.DropIndex(
                name: "IX_PerfilesTrabajador_TenantId_TrabajadorId",
                table: "PerfilesTrabajador");

            migrationBuilder.CreateIndex(
                name: "IX_PerfilesTrabajador_TenantId_TrabajadorId_VigenteDesde",
                table: "PerfilesTrabajador",
                columns: new[] { "TenantId", "TrabajadorId", "VigenteDesde" },
                unique: true);

            migrationBuilder.Sql(VersionEmpezadaNoCambia);
            migrationBuilder.Sql(TrabajadoresConPerfilVigente);
            migrationBuilder.Sql(PerfilesDelContratoVigente);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(PerfilesDelContratoAnterior);
            migrationBuilder.Sql(TrabajadoresConPerfilAnterior);
            migrationBuilder.Sql(QuitaVersionEmpezadaNoCambia);

            migrationBuilder.DropIndex(
                name: "IX_PerfilesTrabajador_TenantId_TrabajadorId_VigenteDesde",
                table: "PerfilesTrabajador");

            // Falla si algún Trabajador tiene dos versiones, y la transacción de la migración lo deshace todo.
            migrationBuilder.CreateIndex(
                name: "IX_PerfilesTrabajador_TenantId_TrabajadorId",
                table: "PerfilesTrabajador",
                columns: new[] { "TenantId", "TrabajadorId" },
                unique: true);

            migrationBuilder.DropColumn(
                name: "VigenteDesde",
                table: "PerfilesTrabajador");
        }
    }
}
