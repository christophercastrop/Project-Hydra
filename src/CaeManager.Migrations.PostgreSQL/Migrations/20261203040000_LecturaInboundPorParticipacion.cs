using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>
    /// IN-44, parte 2b3: la lectura Inbound entre Tenants resuelve el Tenant de la Empresa contratista (Tenant TEC) por la
    /// participación, no por la columna de compatibilidad <c>ContratosAcceso.TenantContratistaId</c>. Reescribe cinco
    /// funciones sin cambiar firma, lenguaje, volatilidad, <c>search_path</c>, propietario ni privilegios
    /// (<c>CREATE OR REPLACE</c>):
    /// <list type="bullet">
    /// <item><c>app_inbound_tec_requerimientos</c>, <c>app_inbound_tec_veredictos</c>, <c>app_inbound_tec_credenciales</c> y
    /// <c>app_inbound_tec_ingresos</c> (lectura inversa del Tenant TEC): el filtro <c>c."TenantContratistaId" = v_tec</c> pasa
    /// a exigir una participación vigente de ese Tenant TEC en el contrato (<see cref="ParticipacionVigenteDelTenantTec"/>).
    /// El resto del cuerpo es, literalmente, el de la migración que creó cada función.</item>
    /// <item><c>app_inbound_tenant_contratista_del_contrato</c> (auxiliar de la lectura del Tenant TCE): devuelve el Tenant
    /// TEC de las participaciones vigentes y vinculadas del contrato. De ella depende <c>app_inbound_lectura_del_contrato</c>
    /// (B-09a2), y de esta <c>app_inbound_autorizacion_del_contrato</c>, <c>app_inbound_documentos_autorizados</c> y
    /// <c>app_inbound_archivo_autorizado</c>, que no cambian de texto (también <c>app_inbound_autorizacion_aplicable</c>, M1,
    /// ya sin uso).</item>
    /// </list>
    /// <para>
    /// La lista de contratos vinculados usa <see cref="ParticipacionVisibleDelTenantTec"/> para poder decidir y preparar
    /// contratos futuros. Queda abierto un hueco en <c>app_inbound_tec_decidir_contrato</c> (20261210230000).
    /// Para decidir un contrato Pendiente de confirmar aún se filtra por la columna de compatibilidad
    /// <c>c."TenantContratistaId"</c> sin comprobar la Participación, incluso si la lista ya oculta el contrato.
    /// </para>
    /// <para>
    /// Vigencia de la participación (D3, DECISION_LOG del 2026-12-02): empezada (<c>FechaAlta</c> ≤ hoy) y Activa, o Retirada
    /// con hoy anterior a <c>FechaRetirada</c>; la Anulada y la eliminada, nunca. Se suma al gate del contrato y de la línea
    /// Inbound, que no cambian. Aplicarla también a la lectura, y no solo a la aptitud, es la lectura más restrictiva de D3.
    /// </para>
    /// <para>
    /// SECURITY: la auxiliar devuelve un solo Tenant TEC y las funciones que dependen de ella solo reciben el contrato. Si un
    /// contrato llegara a tener participaciones vigentes vinculadas a más de un Tenant TEC, la auxiliar devuelve NULL y la
    /// lectura del Tenant TCE se cierra para ese contrato, en vez de elegir uno. Hoy no puede ocurrir: la base solo admite el
    /// vínculo en las participaciones de la Empresa contratista del contrato, con el Tenant TEC del contrato (parte 2b1). El
    /// comando que vincule otras participaciones tendrá que dar a esa lectura la participación como parámetro.
    /// El residual de la parte 2b1 (cambiar <c>ContratosAcceso.EmpresaContratistaId</c> por SQL directo y copiar a mano el
    /// vínculo a las participaciones de la Empresa nueva) no abre nada aquí: las dos Empresas solo pueden nombrar el Tenant
    /// TEC del contrato, que se escribe una sola vez, así que la auxiliar devuelve ese mismo Tenant y no hay redirección.
    /// </para>
    /// <para>
    /// Residuales declarados: el día de <c>FechaRetirada</c> la participación ya no da lectura (D3), igual que en el
    /// dominio, que exige que otra participación activa empiece como muy tarde ese mismo día. Las cuatro lecturas inversas se reescriben desde el texto de su migración de creación: una
    /// migración anterior a esta que redefiniera una de ellas quedaría revertida, y lo impide
    /// <c>LecturaInboundPorParticipacionTests</c>.
    /// </para>
    /// <para>
    /// Compatibilidad: con los datos de hoy el resultado es el mismo que antes. La participación de la Empresa contratista
    /// del contrato nace con <c>FechaAlta</c> igual al inicio del contrato y recibe el Tenant TEC por los disparadores de la
    /// parte 2b1, también cuando vincula la ranura anterior del relevo azul/verde. Misma precondición de despliegue que las
    /// partes 2a y 2b2: la parte 1 desplegada y su ranura anterior retirada, porque un contrato sin participación deja de
    /// dar lectura. El Down devuelve las cinco funciones al texto anterior.
    /// </para>
    /// </summary>
    public partial class LecturaInboundPorParticipacion : Migration
    {
        /// <summary>El filtro que se sustituye en las cuatro funciones de lectura inversa.</summary>
        public const string FiltroPorContrato = "c.\"TenantContratistaId\" = v_tec";

        /// <summary>Usa los nombres de esas funciones: <c>c</c> (contrato), <c>v_tec</c> y <c>v_hoy</c> (día de Europe/Madrid).</summary>
        public const string ParticipacionVigenteDelTenantTec =
            """
            EXISTS (SELECT 1 FROM public."ParticipacionesContratoAcceso" pa
                                    WHERE pa."TenantId" = c."TenantId" AND pa."ContratoAccesoId" = c."Id"
                                      AND pa."TenantContratistaId" = v_tec
                                      AND NOT pa."EstaEliminado"
                                      AND pa."FechaAlta" <= v_hoy
                                      AND (pa."Estado" = 'Activa' OR (pa."Estado" = 'Retirada' AND v_hoy < pa."FechaRetirada")))
            """;

        /// <summary>
        /// La lista del Tenant TEC permite aceptar o rechazar el contrato y preparar asignaciones antes del inicio.
        /// Por eso prescinde de FechaAlta. La lectura documental conserva la vigencia de D3.
        /// </summary>
        public const string ParticipacionVisibleDelTenantTec =
            """
            EXISTS (SELECT 1 FROM public."ParticipacionesContratoAcceso" pa
                                    WHERE pa."TenantId" = c."TenantId" AND pa."ContratoAccesoId" = c."Id"
                                      AND pa."TenantContratistaId" = v_tec
                                      AND NOT pa."EstaEliminado"
                                      AND (pa."Estado" = 'Activa' OR (pa."Estado" = 'Retirada' AND v_hoy < pa."FechaRetirada")))
            """;

        public const string AuxiliarPorParticipacion =
            """
            CREATE OR REPLACE FUNCTION public.app_inbound_tenant_contratista_del_contrato(p_lector uuid, p_contrato uuid, p_hoy date) RETURNS uuid
                LANGUAGE sql STABLE
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
              SELECT CASE WHEN count(DISTINCT pa."TenantContratistaId") = 1 THEN (array_agg(pa."TenantContratistaId"))[1] END
                FROM public."ContratosAcceso" c
                JOIN public."ParticipacionesContratoAcceso" pa
                  ON pa."TenantId" = c."TenantId" AND pa."ContratoAccesoId" = c."Id"
               WHERE c."TenantId" = p_lector
                 AND c."Id" = p_contrato
                 AND NOT c."EstaEliminado"
                 AND c."Estado" IN ('Activo', 'Finalizado')
                 AND c."FechaInicio" <= p_hoy
                 AND (c."FechaFin" IS NULL OR p_hoy <= c."FechaFin")
                 AND (c."FechaCierreReal" IS NULL OR p_hoy <= c."FechaCierreReal")
                 AND pa."TenantContratistaId" IS NOT NULL
                 AND NOT pa."EstaEliminado"
                 AND pa."FechaAlta" <= p_hoy
                 AND (pa."Estado" = 'Activa' OR (pa."Estado" = 'Retirada' AND p_hoy < pa."FechaRetirada"))
                 AND EXISTS (SELECT 1 FROM public."ProductosContratados" pc
                              WHERE pc."TenantId" = p_lector AND pc."Linea" = 'Inbound'
                                AND pc."Estado" = 'Vigente' AND NOT pc."EstaEliminado"
                                AND pc."VigenteDesdeUtc" <= pg_catalog.clock_timestamp());
            $$;
            """;

        /// <summary>El texto de <c>GateInboundConRelojDeEvaluacion</c>, al que vuelve el Down.</summary>
        public const string AuxiliarPorContrato =
            """
            CREATE OR REPLACE FUNCTION public.app_inbound_tenant_contratista_del_contrato(p_lector uuid, p_contrato uuid, p_hoy date) RETURNS uuid
                LANGUAGE sql STABLE
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
              SELECT c."TenantContratistaId"
                FROM public."ContratosAcceso" c
               WHERE c."TenantId" = p_lector
                 AND c."Id" = p_contrato
                 AND NOT c."EstaEliminado"
                 AND c."Estado" IN ('Activo', 'Finalizado')
                 AND c."FechaInicio" <= p_hoy
                 AND (c."FechaFin" IS NULL OR p_hoy <= c."FechaFin")
                 AND (c."FechaCierreReal" IS NULL OR p_hoy <= c."FechaCierreReal")
                 AND c."TenantContratistaId" IS NOT NULL
                 AND EXISTS (SELECT 1 FROM public."ProductosContratados" pc
                              WHERE pc."TenantId" = p_lector AND pc."Linea" = 'Inbound'
                                AND pc."Estado" = 'Vigente' AND NOT pc."EstaEliminado"
                                AND pc."VigenteDesdeUtc" <= pg_catalog.clock_timestamp());
            $$;
            """;

        /// <summary>Las cuatro lecturas inversas, con el texto con que las creó su migración.</summary>
        public static readonly string[] LecturasInversas =
        [
            AnadeLecturaRequerimientosTec.CreaFuncionRequerimientosTec,
            AnadeLecturaVeredictosTec.CreaFuncionVeredictosTec,
            AnadeLecturaCredencialesTec.CreaFuncionCredencialesTec,
            AnadeLecturaIngresosTec.CreaFuncionIngresosTec,
        ];

        /// <summary>
        /// La función tal como la creó su migración, como <c>CREATE OR REPLACE</c> (conserva propietario y privilegios) y sin
        /// el <c>REVOKE</c> y el <c>GRANT</c> que la acompañaban al crearla: esta migración no toca privilegios.
        /// </summary>
        public static string PorContrato(string creaFuncion)
        {
            var funcion = UnaSolaVez(creaFuncion, "CREATE FUNCTION ", "CREATE OR REPLACE FUNCTION ");
            var privilegios = funcion.IndexOf("REVOKE ALL ON FUNCTION ", System.StringComparison.Ordinal);
            if (privilegios < 0 || !funcion[..privilegios].TrimEnd().EndsWith("$$;", System.StringComparison.Ordinal))
                throw new System.InvalidOperationException("Se esperaba el REVOKE justo después del cuerpo de la función.");
            return funcion[..privilegios].TrimEnd();
        }

        /// <summary>La misma función con el filtro del Tenant TEC por participación.</summary>
        public static string PorParticipacion(string creaFuncion) =>
            UnaSolaVez(PorContrato(creaFuncion), FiltroPorContrato, ParticipacionVigenteDelTenantTec);

        // Falla al aplicar, antes de tocar nada, si el texto de origen deja de tener exactamente una aparición: un reemplazo
        // que no hiciera nada dejaría la función por contrato y la migración aplicada.
        internal static string UnaSolaVez(string texto, string anterior, string nuevo)
        {
            var primera = texto.IndexOf(anterior, System.StringComparison.Ordinal);
            if (primera < 0 || texto.IndexOf(anterior, primera + anterior.Length, System.StringComparison.Ordinal) >= 0)
                throw new System.InvalidOperationException($"Se esperaba una sola aparición de «{anterior}».");
            return texto.Remove(primera, anterior.Length).Insert(primera, nuevo);
        }

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(AuxiliarPorParticipacion);
            foreach (var creaFuncion in LecturasInversas)
                migrationBuilder.Sql(PorParticipacion(creaFuncion));
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            foreach (var creaFuncion in LecturasInversas)
                migrationBuilder.Sql(PorContrato(creaFuncion));
            migrationBuilder.Sql(AuxiliarPorContrato);
        }
    }
}
