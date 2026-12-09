using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>
    /// Alinea con la aptitud el día del cierre real del contrato de acceso en las dos lecturas SQL de Inbound que dan
    /// acceso: <c>app_inbound_tec_credenciales()</c> (carné y Credenciales del Tenant TEC) y
    /// <c>app_inbound_tce_asignaciones_confirmadas(uuid, uuid, uuid)</c> (Asignaciones individuales confirmadas del Tenant TCE).
    /// <para>
    /// La aptitud (<c>ValoradorRequisitoInbound.ContratosQueCuentanAsync</c>) y la portería solo cuentan un contrato
    /// <c>Activo</c> y vigente (<c>ContratoAcceso.EstaVigenteEn</c>); la emisión de la credencial
    /// (<c>SujetoAcreditable.LocalizarAsync</c>) exige además que no tenga cierre real. Finalizar un contrato lo pasa a <c>Finalizado</c> en el momento, también con un
    /// cierre real de hoy o futuro, de modo que el día del cierre real ninguna de esas superficies da acceso. Antes, la
    /// lectura del Tenant TCE aceptaba también <c>Finalizado</c> hasta el cierre real, inclusive, y el carné aceptaba solo un
    /// <c>Activo</c> sin cierre real: las dos discrepaban de la aptitud por lados distintos. Ahora las dos usan el mismo
    /// predicado: <c>"Estado" = 'Activo'</c>, ya empezado, sin pasar el fin contratado y sin pasar el cierre real (el día del
    /// cierre cuenta, como en <c>EstaVigenteEn</c>; un <c>Activo</c> con cierre real solo lo deja el relevo azul/verde).
    /// </para>
    /// <para>
    /// <c>"VigenteHasta"</c> del carné es, por Centro, el último día de acceso de sus contratos: para cada contrato el menor
    /// entre el fin contratado y el cierre real (<c>LEAST</c> ignora el nulo), y después el mayor de todos; nulo si alguno no
    /// tiene ninguno de los dos.
    /// </para>
    /// <para>
    /// Deuda declarada, fuera de esta migración: <c>ContratoAcceso.VigenteEn</c> y <c>EstaVigenteEn</c>, y los comentarios
    /// de <c>Finalizar</c> y <c>EstadoEfectivo</c>, siguen diciendo que un <c>Finalizado</c> da acceso hasta su cierre real;
    /// la auxiliar <c>app_inbound_tenant_contratista_del_contrato</c> sigue dando lectura documental a un <c>Finalizado</c>
    /// hasta su cierre real. Si se decidiera que el día del cierre siga dando acceso, habría que cambiar a la vez la
    /// aptitud, <c>LocalizarAsync</c> y estas dos lecturas.
    /// </para>
    /// <para>
    /// Divergencia declarada: el gate D10 de <c>app_inbound_tec_requerimientos()</c>, <c>app_inbound_tec_veredictos()</c> y
    /// <c>app_inbound_tec_ingresos()</c> conserva <c>"FechaCierreReal" IS NULL</c>. Con un <c>Activo</c> con cierre real
    /// futuro (solo en el relevo azul/verde), el carné muestra el Centro y esas lecturas no listan el contrato; la emisión
    /// de la credencial tampoco lo cuenta. Falla cerrado.
    /// </para>
    /// <para>
    /// <c>CREATE OR REPLACE</c> sobre el texto vigente: conserva <c>SECURITY DEFINER</c>, volatilidad, <c>search_path</c>,
    /// propietario y privilegios; no toca tablas, políticas ni la RLS. Compatible con la ranura anterior, que llama a las
    /// mismas firmas. El Down devuelve las dos funciones al texto de <see cref="AnadeAsignacionConfirmadaParaTce"/>.
    /// </para>
    /// </summary>
    public partial class AlineaCierreRealLecturasInboundConAptitud : Migration
    {
        private const string EstadoTceAnterior = "AND c.\"Estado\" IN ('Activo', 'Finalizado')";
        private const string EstadoTceAlineado = "AND c.\"Estado\" = 'Activo'";

        private const string CierreCredencialesAnterior = "AND c.\"FechaCierreReal\" IS NULL";
        private const string CierreCredencialesAlineado = "AND (c.\"FechaCierreReal\" IS NULL OR v_hoy <= c.\"FechaCierreReal\")";

        private const string FinCredencialesAnterior =
            "CASE WHEN v.disponible AND NOT bool_or(c.\"FechaFin\" IS NULL) THEN max(c.\"FechaFin\") END";
        private const string FinCredencialesAlineado =
            "CASE WHEN v.disponible AND NOT bool_or(LEAST(c.\"FechaFin\", c.\"FechaCierreReal\") IS NULL)"
            + " THEN max(LEAST(c.\"FechaFin\", c.\"FechaCierreReal\")) END";

        /// <summary>La lectura del Tenant TCE antes de esta migración, como <c>CREATE OR REPLACE</c> y sin privilegios.</summary>
        public static string AsignacionesTceAnterior =>
            LecturaInboundPorParticipacion.PorContrato(AnadeAsignacionConfirmadaParaTce.CreaLecturaTce).ReplaceLineEndings("\n");

        /// <summary>El carné del Tenant TEC antes de esta migración (<c>CREATE OR REPLACE</c>, sin privilegios).</summary>
        public static string CredencialesAnterior =>
            AnadeAsignacionConfirmadaParaTce.CredencialesConAsignacion.ReplaceLineEndings("\n");

        /// <summary>La lectura del Tenant TCE con el predicado de la aptitud: solo contratos <c>Activo</c>.</summary>
        public static string AsignacionesTceAlineada =>
            UnaSolaVez(AsignacionesTceAnterior, EstadoTceAnterior, EstadoTceAlineado);

        /// <summary>El carné con el predicado de la aptitud y el fin por contrato acotado por el cierre real.</summary>
        public static string CredencialesAlineada =>
            UnaSolaVez(UnaSolaVez(CredencialesAnterior, CierreCredencialesAnterior, CierreCredencialesAlineado),
                FinCredencialesAnterior, FinCredencialesAlineado);

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(AsignacionesTceAlineada);
            migrationBuilder.Sql(CredencialesAlineada);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(CredencialesAnterior);
            migrationBuilder.Sql(AsignacionesTceAnterior);
        }

        // Falla al aplicar, antes de tocar nada, si el texto de origen deja de tener exactamente una aparición: un reemplazo
        // que no hiciera nada dejaría la función sin alinear y la migración aplicada.
        private static string UnaSolaVez(string texto, string anterior, string nuevo)
        {
            var primera = texto.IndexOf(anterior, System.StringComparison.Ordinal);
            if (primera < 0 || texto.IndexOf(anterior, primera + anterior.Length, System.StringComparison.Ordinal) >= 0)
                throw new System.InvalidOperationException($"Se esperaba una sola aparición de «{anterior}».");
            return texto.Remove(primera, anterior.Length).Insert(primera, nuevo);
        }
    }
}
