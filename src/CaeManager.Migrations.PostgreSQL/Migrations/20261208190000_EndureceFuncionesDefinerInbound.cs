using System.Linq;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>
    /// Endurece las funciones <c>SECURITY DEFINER</c> de Inbound que leen o escriben datos entre Tenants (DECISION_LOG del
    /// 2026-12-08, «Funciones SQL de Inbound entre Tenants»: solo endurecer). La base no conoce el ámbito efectivo del actor.
    /// Solo la aplicación comprueba la capacidad y el ámbito efectivo antes de llamar a estas funciones. Con papel Inbound
    /// en una petición Inbound (Q25), la cartera Inbound determina la cola por defecto sin limitar el ámbito efectivo.
    /// Ninguna firma, lenguaje, volatilidad, <c>search_path</c> ni propietario cambia; el comportamiento visible tampoco,
    /// porque los handlers ya descartaban lo que ahora descarta la base.
    /// <list type="bullet">
    /// <item><b><c>app_inbound_tec_ingresos</c> y <c>app_inbound_tec_credenciales</c></b> (lectura inversa del Tenant TEC):
    /// solo devuelven filas de un Trabajador del Tenant TEC del contexto que existe, no está eliminado y no está anonimizado
    /// (<see cref="TrabajadorVivoDelTenantTec"/>, el criterio de <c>AnadeDecisionAsignacionesTce</c> para el cupo y de los
    /// handlers <c>ObtenerIngresosTecQuery</c> y <c>ObtenerCarnesTecQuery</c>). Antes el filtro solo estaba en esos handlers,
    /// y la base entregaba a la aplicación el historial de acceso o la credencial de un Trabajador anonimizado. Se reescriben
    /// desde el texto por participación de <see cref="LecturaInboundPorParticipacion"/>, el vigente, con
    /// <c>CREATE OR REPLACE</c>: conserva propietario y privilegios.</item>
    /// <item><b><c>app_inbound_tce_decidir_asignacion</c></b>: confirmar la asignación de un Trabajador eliminado o
    /// anonimizado (o que ya no existe en el Tenant TEC) responde <c>NoEncontrada</c> sin escribir, la misma respuesta que da
    /// hoy a una asignación que no existe o que no es del contrato: la aplicación ya la conoce y no hace falta un resultado
    /// nuevo. Rechazar no cambia. La comprobación va justo después de encontrar la asignación, antes de <c>Retirada</c> y de
    /// <c>SinCambios</c>, para que esas respuestas no distingan a un Trabajador que la base ya no muestra. Bloquea la fila
    /// del Trabajador con <c>FOR SHARE</c> hasta el COMMIT: una baja o una anonimización en curso no puede confirmarse entre
    /// la comprobación y el UPDATE de la asignación (la de antes se espera y la de después espera a la decisión).</item>
    /// <item><b>Sin consumidor, sin <c>EXECUTE</c></b>: <c>app_inbound_tce_tenants_tec_con_lectura()</c>,
    /// <c>app_inbound_tec_cupo_contrato(uuid)</c> y <c>app_inbound_tec_veredictos()</c> no las llama ningún handler de la
    /// aplicación (<c>ILectorVeredictosTec</c> está registrado, pero nadie lo inyecta). Se retira <c>EXECUTE</c> a los tres
    /// roles de aplicación y a <c>PUBLIC</c>; las funciones siguen existiendo con su propietario. El PR que les dé un
    /// consumidor tendrá que volver a concederlo junto con la autoridad que les falta (participación vigente, consentimiento
    /// o la regla de visibilidad del cupo, según la función).</item>
    /// </list>
    /// <para>
    /// Fuera de esta migración: <c>app_inbound_tec_decidir_contrato</c> no cambia. Sus dos llamadores
    /// (<c>DecidirContratoAccesoTecCommand</c> y <c>DecidirTenantTceCommand</c>) ya escriben la auditoría en la misma
    /// transacción que la llamada, dentro de <c>ITransaccionDeComando</c> y con el mismo <c>DbContext</c>.
    /// <c>app_inbound_tec_requerimientos</c> y <c>app_inbound_senalar</c> tampoco: las reescribe otro incremento.
    /// </para>
    /// <para>
    /// Compatibilidad con la ranura anterior del relevo azul/verde: no llama a las tres funciones que pierden
    /// <c>EXECUTE</c>, y las otras tres conservan firma y forma del resultado. El Down devuelve las funciones al texto anterior y
    /// vuelve a conceder <c>EXECUTE</c> a <c>cae_app_runtime</c>.
    /// </para>
    /// </summary>
    public partial class EndureceFuncionesDefinerInbound : Migration
    {
        /// <summary>
        /// El Trabajador de una fila de la lectura inversa: del Tenant TEC del contexto (<c>v_tec</c>), no eliminado y no
        /// anonimizado. <c>{0}</c> es la columna con su Id.
        /// </summary>
        public const string TrabajadorVivoDelTenantTec =
            """
            EXISTS (SELECT 1 FROM public."Trabajadores" t
                                    WHERE t."TenantId" = v_tec AND t."Id" = {0}
                                      AND NOT t."EstaEliminado" AND t."AnonimizadoEnUtc" IS NULL)
            """;

        /// <summary>Las tres funciones sin consumidor en la aplicación, con su firma.</summary>
        public static readonly string[] SinConsumidor =
        [
            "public.app_inbound_tce_tenants_tec_con_lectura()",
            "public.app_inbound_tec_cupo_contrato(uuid)",
            "public.app_inbound_tec_veredictos()",
        ];

        /// <summary>El ancla de los ingresos: el filtro del origen de la entrada, que aparece una vez.</summary>
        public const string AnclaIngresos = "AND e.\"TenantOrigenId\" = v_tec";

        /// <summary>El ancla de las credenciales: la baja lógica de la credencial, dentro del CTE, que aparece una vez.</summary>
        public const string AnclaCredenciales = "AND NOT cr.\"EstaEliminado\"";

        /// <summary>El ancla de la decisión: la primera comprobación tras encontrar la asignación.</summary>
        public const string AnclaDecision = "IF v_retirada IS NOT NULL THEN";

        /// <summary>La comprobación que se añade a la decisión, justo antes de <see cref="AnclaDecision"/>.</summary>
        public const string ConfirmarExigeTrabajadorVivo =
            """
            -- Confirmar exige un Trabajador vivo del Tenant TEC: uno eliminado o anonimizado responde como una asignación
                -- que no existe, antes de Retirada y SinCambios. Rechazar no lo mira. FOR SHARE hasta el COMMIT: la baja y
                -- la anonimización son UPDATE de columnas que no son clave (FOR NO KEY UPDATE), que choca con FOR SHARE y
                -- no con FOR KEY SHARE. Una que llegue antes se espera y, al confirmarse, la fila ya no cumple el WHERE.
                IF p_confirmar THEN
                    PERFORM 1 FROM public."Trabajadores" t
                     WHERE t."TenantId" = v_tec AND t."Id" = v_trabajador
                       AND NOT t."EstaEliminado" AND t."AnonimizadoEnUtc" IS NULL
                       FOR SHARE;
                    IF NOT FOUND THEN
                        RETURN 'NoEncontrada';
                    END IF;
                END IF;
                IF v_retirada IS NOT NULL THEN
            """;

        public static string IngresosVigente =>
            LecturaInboundPorParticipacion.PorParticipacion(AnadeLecturaIngresosTec.CreaFuncionIngresosTec);

        public static string CredencialesVigente =>
            LecturaInboundPorParticipacion.PorParticipacion(AnadeLecturaCredencialesTec.CreaFuncionCredencialesTec);

        public static string DecisionVigente =>
            ComoReemplazo(AnadeDecisionAsignacionesTce.CreaFuncionDecidirAsignacion.ReplaceLineEndings("\n"));

        public static string IngresosEndurecida =>
            UnaSolaVez(IngresosVigente, AnclaIngresos,
                AnclaIngresos + "\n                       AND " + string.Format(TrabajadorVivoDelTenantTec, "e.\"TrabajadorOrigenId\"")).ReplaceLineEndings("\n");

        public static string CredencialesEndurecida =>
            UnaSolaVez(CredencialesVigente, AnclaCredenciales,
                AnclaCredenciales + "\n                           AND " + string.Format(TrabajadorVivoDelTenantTec, "cr.\"TrabajadorOrigenId\"")).ReplaceLineEndings("\n");

        public static string DecisionEndurecida =>
            UnaSolaVez(
                UnaSolaVez(
                    UnaSolaVez(
                        UnaSolaVez(DecisionVigente,
                            "v_retirada timestamp with time zone;", "v_retirada timestamp with time zone;\n    v_trabajador uuid;"),
                        "SELECT a.\"Estado\"::text, a.\"RetiradaEnUtc\"", "SELECT a.\"Estado\"::text, a.\"RetiradaEnUtc\", a.\"TrabajadorId\""),
                    "INTO v_estado, v_retirada", "INTO v_estado, v_retirada, v_trabajador"),
                AnclaDecision, ConfirmarExigeTrabajadorVivo.ReplaceLineEndings("\n"));

        /// <summary>Retira <c>EXECUTE</c> de las funciones sin consumidor a todos los roles de aplicación y a PUBLIC.</summary>
        public static string RetiraEjecucion { get; } = string.Join("\n", SinConsumidor.Select(f =>
            $"REVOKE ALL ON FUNCTION {f} FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;"));

        /// <summary>El Down: el <c>GRANT</c> con el que las creó su migración.</summary>
        public static string DevuelveEjecucion { get; } = string.Join("\n", SinConsumidor.Select(f =>
            $"GRANT EXECUTE ON FUNCTION {f} TO cae_app_runtime;"));

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(IngresosEndurecida);
            migrationBuilder.Sql(CredencialesEndurecida);
            migrationBuilder.Sql(DecisionEndurecida);
            migrationBuilder.Sql(RetiraEjecucion);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(DevuelveEjecucion);
            migrationBuilder.Sql(DecisionVigente);
            migrationBuilder.Sql(CredencialesVigente);
            migrationBuilder.Sql(IngresosVigente);
        }

        // La función como CREATE OR REPLACE (conserva propietario y privilegios) y sin el REVOKE y el GRANT que la acompañaban
        // al crearla: esta migración no toca sus privilegios.
        private static string ComoReemplazo(string creaFuncion)
        {
            var funcion = UnaSolaVez(creaFuncion, "CREATE FUNCTION ", "CREATE OR REPLACE FUNCTION ");
            var privilegios = funcion.IndexOf("REVOKE ALL ON FUNCTION ", System.StringComparison.Ordinal);
            if (privilegios < 0 || !funcion[..privilegios].TrimEnd().EndsWith("$$;", System.StringComparison.Ordinal))
                throw new System.InvalidOperationException("Se esperaba el REVOKE justo después del cuerpo de la función.");
            return funcion[..privilegios].TrimEnd();
        }

        // Falla al aplicar, antes de tocar nada, si el texto de origen deja de tener exactamente una aparición del ancla: un
        // reemplazo que no hiciera nada dejaría la función sin endurecer y la migración aplicada.
        private static string UnaSolaVez(string texto, string anterior, string nuevo)
        {
            var primera = texto.IndexOf(anterior, System.StringComparison.Ordinal);
            if (primera < 0 || texto.IndexOf(anterior, primera + anterior.Length, System.StringComparison.Ordinal) >= 0)
                throw new System.InvalidOperationException($"Se esperaba una sola aparición de «{anterior}».");
            return texto.Remove(primera, anterior.Length).Insert(primera, nuevo);
        }
    }
}
