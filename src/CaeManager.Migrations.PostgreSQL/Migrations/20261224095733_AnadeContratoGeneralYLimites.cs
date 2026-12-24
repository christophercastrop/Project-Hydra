using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>
    /// Contrato general del Centro, nombre del contrato y límites de Trabajadores (Chris, 2026-12-23 y 24).
    /// <list type="bullet">
    /// <item>En un contrato general cada Empresa contratista tiene su fila y todas comparten <c>ContratoGeneralId</c>. La exclusión
    /// <c>EX_ContratosAcceso_GeneralUnicoPorCentro</c> impide dos contratos generales a la vez en un Centro.</item>
    /// <item>El límite no es del contrato entero: <c>CupoTrabajadores</c> cuenta los Trabajadores propios de la Empresa contratista
    /// y <c>CupoTrabajadoresSubcontratista</c>, los de cada subcontratista por separado (la Empresa del Trabajador, con
    /// <c>EsPropia</c> a falso, o su Subcontrata heredada). Un Trabajador sin empleadora conocida cuenta como propio.</item>
    /// <item><c>app_inbound_tce_decidir_asignacion</c> conserva firma y privilegios, pero el límite ya no se supera: ignora
    /// <c>p_superar_cupo</c> y responde <c>SuperaCupo</c>, que la ranura anterior ya sabe leer.</item>
    /// <item><c>app_inbound_tec_limites_superados</c> dice al Tenant TEC qué límites superaría asignar unos Trabajadores suyos a un
    /// contrato, contando las asignaciones pendientes y las confirmadas. Es exacta porque se llama después de
    /// <c>app_inbound_tec_participacion_asignable</c>, en la misma transacción: su candado serializa las asignaciones del
    /// contrato y su FOR SHARE hace esperar a un cambio de límites. Sin filas, caben.</item>
    /// <item><c>app_inbound_tce_ocupacion_contratos</c> da al Tenant TCE cuántas plazas están ocupadas, solo cifras y solo de los
    /// contratos cuyas asignaciones ya puede leer.</item>
    /// </list>
    /// Compatible con la ranura anterior: columnas nuevas que admiten nulo y restricciones que cumplen sus escrituras. Hasta que se
    /// retira, la ranura anterior asigna sin mirar el límite; la confirmación sí lo cumple, porque está en la base.
    /// </summary>
    public partial class AnadeContratoGeneralYLimites : Migration
    {
        public const string ContratoGeneralUnico =
            """
            ALTER TABLE public."ContratosAcceso"
                ADD CONSTRAINT "EX_ContratosAcceso_GeneralUnicoPorCentro"
                EXCLUDE USING gist ("TenantId" WITH =, "CentroId" WITH =, "ContratoGeneralId" WITH <>,
                                    daterange("FechaInicio", "FechaFin", '[]') WITH &&)
                WHERE ("ContratoGeneralId" IS NOT NULL AND NOT "EstaEliminado" AND "FechaCierreReal" IS NULL
                       AND "Estado" IN ('PendienteDeConfirmar', 'Activo', 'Suspendido'));
            """;

        // Si el Trabajador es de la propia Empresa contratista y, si no, de qué subcontratista. Usa t y e.
        private const string EsPropio = "(t.\"SubcontrataId\" IS NULL AND COALESCE(e.\"EsPropia\", true))";
        private const string Subcontratista = "COALESCE(t.\"SubcontrataId\", t.\"EmpresaId\")";
        private const string ConEmpleadora =
            "LEFT JOIN public.\"Empresas\" e ON e.\"TenantId\" = t.\"TenantId\" AND e.\"Id\" = t.\"EmpresaId\"";

        private const string LimiteDelTrabajador =
            $$"""
            IF p_confirmar THEN
                    -- El límite que le toca: el de la Empresa contratista o el de su subcontratista.
                    SELECT {{EsPropio}}, {{Subcontratista}}
                      INTO v_propio, v_subcontratista
                      FROM public."Trabajadores" t
                      {{ConEmpleadora}}
                     WHERE t."TenantId" = v_tec AND t."Id" = v_trabajador;
                    IF NOT v_propio THEN
                        v_cupo := v_cupo_subcontratista;
                    END IF;
                END IF;
                IF p_confirmar AND v_cupo IS NOT NULL THEN
            """;

        /// <summary>La decisión con el límite por Empresa contratista o por subcontratista, sin forma de superarlo.</summary>
        public static string DecisionConLimites
        {
            get
            {
                var sql = AcotaDecisionesYRequerimientosInbound.DecisionAcotada;
                sql = UnaSolaVez(sql, "v_trabajador uuid;",
                    "v_trabajador uuid;\n    v_propio boolean;\n    v_subcontratista uuid;\n    v_cupo_subcontratista integer;");
                sql = UnaSolaVez(sql, "c.\"CentroId\", c.\"CupoTrabajadores\"",
                    "c.\"CentroId\", c.\"CupoTrabajadores\", c.\"CupoTrabajadoresSubcontratista\"");
                sql = UnaSolaVez(sql, "INTO v_tec, v_centro, v_cupo", "INTO v_tec, v_centro, v_cupo, v_cupo_subcontratista");
                sql = UnaSolaVez(sql, "IF p_confirmar AND v_cupo IS NOT NULL THEN", LimiteDelTrabajador.ReplaceLineEndings("\n"));
                sql = UnaSolaVez(sql, "JOIN public.\"Trabajadores\" t ON t.\"TenantId\" = a.\"TenantId\" AND t.\"Id\" = a.\"TrabajadorId\"",
                    "JOIN public.\"Trabajadores\" t ON t.\"TenantId\" = a.\"TenantId\" AND t.\"Id\" = a.\"TrabajadorId\"\n          " + ConEmpleadora);
                sql = UnaSolaVez(sql, "a.\"RetiradaEnUtc\" IS NULL AND a.\"Estado\" = 'Confirmada'",
                    $"{EsPropio} = v_propio AND (v_propio OR {Subcontratista} = v_subcontratista)\n           " +
                    "AND a.\"RetiradaEnUtc\" IS NULL AND a.\"Estado\" = 'Confirmada'");
                return UnaSolaVez(sql, "IF v_supera AND NOT COALESCE(p_superar_cupo, false) THEN", "IF v_supera THEN");
            }
        }

        private const string Guardia =
            """
                IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles
                                WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                    RAISE EXCEPTION 'El rol % no evita la RLS: la lectura Inbound no puede comprobar los datos del Tenant propietario', current_user;
                END IF;
                IF NOT COALESCE(public.app_ctx_valido(), false) OR public.app_ctx_tenant_id() IS NULL OR public.app_ctx_usuario_id() IS NULL THEN
                    RAISE EXCEPTION 'Sin contexto firmado con Tenant y usuario: no se lee nada de otro Tenant.' USING ERRCODE = '42501';
                END IF;
            """;

        public static readonly string FuncionLimitesSuperados =
            $$"""
            CREATE FUNCTION public.app_inbound_tec_limites_superados(p_contrato uuid, p_trabajadores uuid[])
                RETURNS TABLE("DeSubcontratista" boolean, "Limite" integer)
                LANGUAGE plpgsql VOLATILE SECURITY DEFINER
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
            #variable_conflict use_column
            DECLARE
                v_tec uuid;
            BEGIN
            {{Guardia}}
                IF pg_catalog.current_setting('transaction_isolation') <> 'read committed' THEN
                    RAISE EXCEPTION 'El límite de Trabajadores solo se comprueba en READ COMMITTED: con otra instantánea no se cumple.' USING ERRCODE = '25000';
                END IF;
                v_tec := public.app_ctx_tenant_id();
                RETURN QUERY
                    WITH contrato AS (
                        SELECT c."Id", c."CentroId", c."CupoTrabajadores", c."CupoTrabajadoresSubcontratista"
                          FROM public."ContratosAcceso" c
                         WHERE c."Id" = p_contrato
                           AND c."TenantContratistaId" = v_tec AND c."TenantId" <> v_tec AND NOT c."EstaEliminado"),
                    grupos AS (
                        SELECT x.propio, pg_catalog.count(*)::integer AS plazas
                          FROM (SELECT {{EsPropio}} AS propio, {{Subcontratista}} AS subcontratista,
                                       t."Id" = ANY(p_trabajadores) AS nuevo
                                  FROM public."Trabajadores" t
                                  {{ConEmpleadora}}
                                 WHERE t."TenantId" = v_tec AND NOT t."EstaEliminado" AND t."AnonimizadoEnUtc" IS NULL
                                   AND (t."Id" = ANY(p_trabajadores)
                                        OR EXISTS (SELECT 1 FROM contrato c
                                                     JOIN public."AsignacionesTrabajadorContratoAcceso" a
                                                       ON a."ContratoAccesoId" = c."Id" AND a."CentroId" = c."CentroId"
                                                    WHERE a."TenantId" = v_tec AND a."TrabajadorId" = t."Id"
                                                      AND a."RetiradaEnUtc" IS NULL
                                                      AND a."Estado" IN ('PendienteDeConfirmar', 'Confirmada')))) x
                         GROUP BY x.propio, CASE WHEN x.propio THEN NULL ELSE x.subcontratista END
                        HAVING pg_catalog.bool_or(x.nuevo))
                    SELECT NOT g.propio, CASE WHEN g.propio THEN c."CupoTrabajadores" ELSE c."CupoTrabajadoresSubcontratista" END
                      FROM contrato c CROSS JOIN grupos g
                     WHERE g.plazas > CASE WHEN g.propio THEN c."CupoTrabajadores" ELSE c."CupoTrabajadoresSubcontratista" END
                     ORDER BY 1;
            END;
            $$;
            REVOKE ALL ON FUNCTION public.app_inbound_tec_limites_superados(uuid, uuid[]) FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;
            GRANT EXECUTE ON FUNCTION public.app_inbound_tec_limites_superados(uuid, uuid[]) TO cae_app_runtime;
            """.ReplaceLineEndings("\n");

        // Mismo filtro que app_inbound_tce_asignaciones_pendientes: contrato Activo del Tenant TCE con lectura vigente.
        public static readonly string FuncionOcupacionContratos =
            $$"""
            CREATE FUNCTION public.app_inbound_tce_ocupacion_contratos(p_contratos uuid[])
                RETURNS TABLE("ContratoAccesoId" uuid, "DeLaEmpresaContratista" integer, "MaximoDeUnaSubcontratista" integer)
                LANGUAGE plpgsql STABLE SECURITY DEFINER
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
            #variable_conflict use_column
            DECLARE
                v_tce uuid;
                v_hoy date;
            BEGIN
            {{Guardia}}
                v_tce := public.app_ctx_tenant_id();
                v_hoy := (pg_catalog.clock_timestamp() AT TIME ZONE 'Europe/Madrid')::date;
                RETURN QUERY
                    WITH ocupadas AS (
                        SELECT c."Id" AS contrato, {{EsPropio}} AS propio, {{Subcontratista}} AS subcontratista,
                               pg_catalog.count(t."Id")::integer AS plazas
                          FROM public."ContratosAcceso" c
                          LEFT JOIN public."AsignacionesTrabajadorContratoAcceso" a
                            ON a."TenantTceId" = c."TenantId" AND a."ContratoAccesoId" = c."Id"
                           AND a."CentroId" = c."CentroId" AND a."TenantId" = c."TenantContratistaId"
                           AND a."RetiradaEnUtc" IS NULL AND a."Estado" IN ('PendienteDeConfirmar', 'Confirmada')
                          LEFT JOIN public."Trabajadores" t
                            ON t."TenantId" = a."TenantId" AND t."Id" = a."TrabajadorId"
                           AND NOT t."EstaEliminado" AND t."AnonimizadoEnUtc" IS NULL
                          {{ConEmpleadora}}
                         WHERE c."TenantId" = v_tce AND c."Id" = ANY(p_contratos)
                           AND c."Estado" = 'Activo' AND c."FechaCierreReal" IS NULL AND c."TenantContratistaId" <> v_tce
                           AND EXISTS (SELECT 1 FROM public.app_inbound_lectura_del_contrato(v_tce, c."Id", v_hoy) l
                                        WHERE l.tenant_contratista = c."TenantContratistaId" AND l.centro_id = c."CentroId")
                         GROUP BY 1, 2, 3)
                    SELECT o.contrato,
                           COALESCE(pg_catalog.sum(o.plazas) FILTER (WHERE o.propio), 0)::integer,
                           COALESCE(pg_catalog.max(o.plazas) FILTER (WHERE NOT o.propio), 0)::integer
                      FROM ocupadas o
                     GROUP BY o.contrato;
            END;
            $$;
            REVOKE ALL ON FUNCTION public.app_inbound_tce_ocupacion_contratos(uuid[]) FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;
            GRANT EXECUTE ON FUNCTION public.app_inbound_tce_ocupacion_contratos(uuid[]) TO cae_app_runtime;
            """.ReplaceLineEndings("\n");

        // Volver atrás no puede inventar un cargo, un respaldo ni un límite del contrato entero: si ya hay datos nuevos, se para.
        public const string SinDatosNuevos =
            """
            DO $sin_datos$
            BEGIN
                IF EXISTS (SELECT 1 FROM public."ExcepcionesRequisito" WHERE "AutorizadoPorCargo" IS NULL OR "DocumentoRespaldoId" IS NULL)
                   OR EXISTS (SELECT 1 FROM public."ContratosAcceso"
                               WHERE "ContratoGeneralId" IS NOT NULL OR "CupoTrabajadoresSubcontratista" IS NOT NULL) THEN
                    RAISE EXCEPTION 'Hay contratos generales, límites por subcontratista o requisitos no exigidos en el alta: revertir los perdería.';
                END IF;
            END;
            $sin_datos$;
            """;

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
            migrationBuilder.DropCheckConstraint(
                name: "CK_ContratosAcceso_MotivoSiHayCupo",
                table: "ContratosAcceso");

            migrationBuilder.AlterColumn<Guid>(
                name: "DocumentoRespaldoId",
                table: "ExcepcionesRequisito",
                type: "uuid",
                nullable: true,
                oldClrType: typeof(Guid),
                oldType: "uuid");

            migrationBuilder.AlterColumn<string>(
                name: "AutorizadoPorCargo",
                table: "ExcepcionesRequisito",
                type: "character varying(150)",
                maxLength: 150,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "character varying(150)",
                oldMaxLength: 150);

            migrationBuilder.AddColumn<Guid>(
                name: "ContratoGeneralId",
                table: "ContratosAcceso",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "CupoTrabajadoresSubcontratista",
                table: "ContratosAcceso",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Nombre",
                table: "ContratosAcceso",
                type: "character varying(120)",
                maxLength: 120,
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_ExcepcionesRequisito_CargoConRespaldo",
                table: "ExcepcionesRequisito",
                sql: "(\"AutorizadoPorCargo\" IS NULL) = (\"DocumentoRespaldoId\" IS NULL)");

            migrationBuilder.CreateIndex(
                name: "UX_ContratosAcceso_EmpresaEnGeneral",
                table: "ContratosAcceso",
                columns: new[] { "TenantId", "ContratoGeneralId", "EmpresaContratistaId" },
                unique: true,
                filter: "\"ContratoGeneralId\" IS NOT NULL AND NOT \"EstaEliminado\" AND \"FechaCierreReal\" IS NULL AND \"Estado\" IN ('PendienteDeConfirmar', 'Activo', 'Suspendido')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ContratosAcceso_CupoSubcontratistaPositivo",
                table: "ContratosAcceso",
                sql: "\"CupoTrabajadoresSubcontratista\" IS NULL OR \"CupoTrabajadoresSubcontratista\" > 0");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ContratosAcceso_MotivoSiHayCupo",
                table: "ContratosAcceso",
                sql: "(\"CupoTrabajadores\" IS NULL AND \"CupoSubcontratas\" IS NULL AND \"CupoTrabajadoresSubcontratista\" IS NULL) = (\"MotivoCupo\" IS NULL) AND (\"MotivoCupo\" IS NULL OR \"MotivoCupo\" ~ '[^[:space:]]')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ContratosAcceso_NombreNoEnBlanco",
                table: "ContratosAcceso",
                sql: "\"Nombre\" IS NULL OR \"Nombre\" ~ '[^[:space:]]'");

            migrationBuilder.Sql(ContratoGeneralUnico);
            migrationBuilder.Sql(DecisionConLimites);
            migrationBuilder.Sql(FuncionLimitesSuperados);
            migrationBuilder.Sql(FuncionOcupacionContratos);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(SinDatosNuevos);
            migrationBuilder.Sql("DROP FUNCTION public.app_inbound_tce_ocupacion_contratos(uuid[]);");
            migrationBuilder.Sql("DROP FUNCTION public.app_inbound_tec_limites_superados(uuid, uuid[]);");
            migrationBuilder.Sql(AcotaDecisionesYRequerimientosInbound.DecisionAcotada);
            migrationBuilder.Sql("ALTER TABLE public.\"ContratosAcceso\" DROP CONSTRAINT \"EX_ContratosAcceso_GeneralUnicoPorCentro\";");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ExcepcionesRequisito_CargoConRespaldo",
                table: "ExcepcionesRequisito");

            migrationBuilder.DropIndex(
                name: "UX_ContratosAcceso_EmpresaEnGeneral",
                table: "ContratosAcceso");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ContratosAcceso_CupoSubcontratistaPositivo",
                table: "ContratosAcceso");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ContratosAcceso_MotivoSiHayCupo",
                table: "ContratosAcceso");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ContratosAcceso_NombreNoEnBlanco",
                table: "ContratosAcceso");

            migrationBuilder.DropColumn(
                name: "ContratoGeneralId",
                table: "ContratosAcceso");

            migrationBuilder.DropColumn(
                name: "CupoTrabajadoresSubcontratista",
                table: "ContratosAcceso");

            migrationBuilder.DropColumn(
                name: "Nombre",
                table: "ContratosAcceso");

            migrationBuilder.AlterColumn<Guid>(
                name: "DocumentoRespaldoId",
                table: "ExcepcionesRequisito",
                type: "uuid",
                nullable: false,
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);

            migrationBuilder.AlterColumn<string>(
                name: "AutorizadoPorCargo",
                table: "ExcepcionesRequisito",
                type: "character varying(150)",
                maxLength: 150,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "character varying(150)",
                oldMaxLength: 150,
                oldNullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_ContratosAcceso_MotivoSiHayCupo",
                table: "ContratosAcceso",
                sql: "(\"CupoTrabajadores\" IS NULL AND \"CupoSubcontratas\" IS NULL) = (\"MotivoCupo\" IS NULL) AND (\"MotivoCupo\" IS NULL OR \"MotivoCupo\" ~ '[^[:space:]]')");
        }
    }
}
