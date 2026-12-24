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
    /// <item>El límite no es del contrato entero: <c>CupoTrabajadoresSubcontratista</c> cuenta los Trabajadores de cada
    /// subcontratista por separado y <c>CupoTrabajadores</c>, los demás. Subcontratista es la que el Tenant TCE tiene en el contrato
    /// como Participación hija activa, reconocida por el CIF de la empleadora del Trabajador. Lo que diga solo el Tenant TEC no
    /// basta: la empleadora que no figura en el contrato, o no tiene CIF, cuenta con la Empresa contratista.</item>
    /// <item><c>app_inbound_tce_decidir_asignacion</c> conserva firma y privilegios, pero el límite ya no se supera: ignora
    /// <c>p_superar_cupo</c> y responde <c>SuperaCupo</c>, que la ranura anterior ya sabe leer.</item>
    /// <item><c>app_inbound_tec_limites_superados</c> dice al Tenant TEC qué límites superaría asignar unos Trabajadores suyos a un
    /// contrato, contando las asignaciones pendientes y las confirmadas. Es exacta porque se llama después de
    /// <c>app_inbound_tec_participacion_asignable</c>, en la misma transacción: su candado serializa las asignaciones del
    /// contrato y su FOR SHARE hace esperar a un cambio de límites o de subcontratistas. Sin filas, caben; si
    /// el contrato no admite asignaciones, falla. No dice la cifra del límite.</item>
    /// </list>
    /// Compatible con la ranura anterior: columnas nuevas que admiten nulo o son generadas, ninguna columna suya pasa a admitirlo
    /// (<see cref="RespaldoOpcional"/>) y restricciones que cumplen sus escrituras, con una
    /// salvedad: si un contrato ya tiene límite por subcontratista, que la ranura anterior no conoce, quitarle desde ella el motivo
    /// se rechaza (<c>CK_ContratosAcceso_MotivoSiHayCupo</c>) y no se guarda nada. Hasta completar el relevo, los límites nuevos
    /// rigen en la confirmación, que está en la base.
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

        // Lo decidido al dar de alta el contrato no tiene documento de respaldo. La columna sigue sin admitir nulo, para que la ranura
        // anterior pueda leer la fila, y la FK pasa a una columna generada que sí es nula cuando no hay documento.
        public const string RespaldoOpcional =
            """
            ALTER TABLE public."ExcepcionesRequisito" DROP CONSTRAINT "FK_ExcepcionesRequisito_Documentos_TenantId_DocumentoRespaldoId";
            ALTER TABLE public."ExcepcionesRequisito"
                ADD COLUMN "RespaldoReferenciadoId" uuid
                GENERATED ALWAYS AS (NULLIF("DocumentoRespaldoId", '00000000-0000-0000-0000-000000000000'::uuid)) STORED;
            ALTER TABLE public."ExcepcionesRequisito"
                ADD CONSTRAINT "FK_ExcepcionesRequisito_Documentos_TenantId_DocumentoRespaldoId"
                FOREIGN KEY ("TenantId", "RespaldoReferenciadoId") REFERENCES public."Documentos" ("TenantId", "Id") ON DELETE RESTRICT;
            """;

        public const string RespaldoObligatorio =
            """
            ALTER TABLE public."ExcepcionesRequisito" DROP CONSTRAINT "FK_ExcepcionesRequisito_Documentos_TenantId_DocumentoRespaldoId";
            ALTER TABLE public."ExcepcionesRequisito" DROP COLUMN "RespaldoReferenciadoId";
            ALTER TABLE public."ExcepcionesRequisito"
                ADD CONSTRAINT "FK_ExcepcionesRequisito_Documentos_TenantId_DocumentoRespaldoId"
                FOREIGN KEY ("TenantId", "DocumentoRespaldoId") REFERENCES public."Documentos" ("TenantId", "Id") ON DELETE RESTRICT;
            """;

        // De qué subcontratista del contrato es el Trabajador t: la Empresa que el Tenant TCE tiene como Participación hija activa y que
        // lleva el mismo CIF que su empleadora. Nulo si no hay ninguna, y entonces cuenta con la Empresa contratista.
        private const string Subcontratista = "d.\"EmpresaContratistaId\"";
        private const string ConSubcontratista =
            """
            LEFT JOIN LATERAL (
                        SELECT pa."EmpresaContratistaId"
                          FROM public."Empresas" e
                          JOIN public."Empresas" s ON s."TenantId" = v_tce AND s."Cif" = e."Cif"
                          JOIN public."ParticipacionesContratoAcceso" pa
                            ON pa."TenantId" = v_tce AND pa."ContratoAccesoId" = p_contrato AND pa."EmpresaContratistaId" = s."Id"
                         WHERE e."TenantId" = v_tec AND e."Id" = COALESCE(t."EmpresaId", t."SubcontrataId")
                           AND pa."ParticipacionPadreId" IS NOT NULL AND pa."Estado" = 'Activa' AND NOT pa."EstaEliminado"
                         LIMIT 1) d ON true
            """;

        private const string LimiteDelTrabajador =
            $$"""
            IF p_confirmar THEN
                    -- El límite que le toca: el de la Empresa contratista o el de su subcontratista en este contrato.
                    SELECT {{Subcontratista}}
                      INTO v_subcontratista
                      FROM public."Trabajadores" t
                      {{ConSubcontratista}}
                     WHERE t."TenantId" = v_tec AND t."Id" = v_trabajador;
                    IF v_subcontratista IS NOT NULL THEN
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
                    "v_trabajador uuid;\n    v_subcontratista uuid;\n    v_cupo_subcontratista integer;");
                sql = UnaSolaVez(sql, "c.\"CentroId\", c.\"CupoTrabajadores\"",
                    "c.\"CentroId\", c.\"CupoTrabajadores\", c.\"CupoTrabajadoresSubcontratista\"");
                sql = UnaSolaVez(sql, "INTO v_tec, v_centro, v_cupo", "INTO v_tec, v_centro, v_cupo, v_cupo_subcontratista");
                sql = UnaSolaVez(sql, "IF p_confirmar AND v_cupo IS NOT NULL THEN", LimiteDelTrabajador.ReplaceLineEndings("\n"));
                sql = UnaSolaVez(sql, "JOIN public.\"Trabajadores\" t ON t.\"TenantId\" = a.\"TenantId\" AND t.\"Id\" = a.\"TrabajadorId\"",
                    "JOIN public.\"Trabajadores\" t ON t.\"TenantId\" = a.\"TenantId\" AND t.\"Id\" = a.\"TrabajadorId\"\n          " + ConSubcontratista.ReplaceLineEndings("\n"));
                sql = UnaSolaVez(sql, "a.\"RetiradaEnUtc\" IS NULL AND a.\"Estado\" = 'Confirmada'",
                    $"{Subcontratista} IS NOT DISTINCT FROM v_subcontratista\n           " +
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
                RETURNS TABLE("DeSubcontratista" boolean)
                LANGUAGE plpgsql VOLATILE SECURITY DEFINER
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
            #variable_conflict use_column
            DECLARE
                v_tec uuid;
                v_tce uuid;
                v_centro uuid;
                v_cupo integer;
                v_cupo_subcontratista integer;
            BEGIN
            {{Guardia}}
                IF pg_catalog.current_setting('transaction_isolation') <> 'read committed' THEN
                    RAISE EXCEPTION 'El límite de Trabajadores solo se comprueba en READ COMMITTED: con otra instantánea no se cumple.' USING ERRCODE = '25000';
                END IF;
                v_tec := public.app_ctx_tenant_id();
                SELECT c."TenantId", c."CentroId", c."CupoTrabajadores", c."CupoTrabajadoresSubcontratista"
                  INTO v_tce, v_centro, v_cupo, v_cupo_subcontratista
                  FROM public."ContratosAcceso" c
                 WHERE c."Id" = p_contrato
                   AND c."TenantContratistaId" = v_tec AND c."TenantId" <> v_tec AND NOT c."EstaEliminado"
                   -- Las mismas condiciones que app_inbound_tec_participacion_asignable: quien llama ya las ha comprobado.
                   AND c."Estado" IN ('PendienteDeConfirmar', 'Activo', 'Suspendido') AND c."FechaCierreReal" IS NULL
                   AND EXISTS (SELECT 1 FROM public."ParticipacionesContratoAcceso" pa
                                WHERE pa."TenantId" = c."TenantId" AND pa."ContratoAccesoId" = c."Id"
                                  AND pa."TenantContratistaId" = v_tec AND NOT pa."EstaEliminado" AND pa."Estado" = 'Activa')
                   AND EXISTS (SELECT 1 FROM public."ProductosContratados" pc
                                WHERE pc."TenantId" = c."TenantId" AND pc."Linea" = 'Inbound'
                                  AND pc."Estado" = 'Vigente' AND NOT pc."EstaEliminado"
                                  AND pc."VigenteDesdeUtc" <= pg_catalog.clock_timestamp());
                IF NOT FOUND THEN
                    -- Sin filas querría decir que caben: lo que no se puede comprobar no se da por bueno.
                    RAISE EXCEPTION 'El contrato no admite asignaciones: su límite de Trabajadores no se puede comprobar.' USING ERRCODE = 'P0002';
                END IF;
                RETURN QUERY
                    SELECT DISTINCT x.subcontratista IS NOT NULL
                      FROM (SELECT {{Subcontratista}} AS subcontratista, t."Id" = ANY(p_trabajadores) AS nuevo
                              FROM public."Trabajadores" t
                              {{ConSubcontratista}}
                             WHERE t."TenantId" = v_tec AND NOT t."EstaEliminado" AND t."AnonimizadoEnUtc" IS NULL
                               AND (t."Id" = ANY(p_trabajadores)
                                    OR EXISTS (SELECT 1 FROM public."AsignacionesTrabajadorContratoAcceso" a
                                                WHERE a."TenantId" = v_tec AND a."TrabajadorId" = t."Id"
                                                  AND a."ContratoAccesoId" = p_contrato AND a."CentroId" = v_centro
                                                  AND a."RetiradaEnUtc" IS NULL
                                                  AND a."Estado" IN ('PendienteDeConfirmar', 'Confirmada')))) x
                     GROUP BY x.subcontratista
                    HAVING pg_catalog.bool_or(x.nuevo)
                       AND pg_catalog.count(*) > CASE WHEN x.subcontratista IS NULL THEN v_cupo ELSE v_cupo_subcontratista END
                     ORDER BY 1;
            END;
            $$;
            REVOKE ALL ON FUNCTION public.app_inbound_tec_limites_superados(uuid, uuid[]) FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;
            GRANT EXECUTE ON FUNCTION public.app_inbound_tec_limites_superados(uuid, uuid[]) TO cae_app_runtime;
            """.ReplaceLineEndings("\n");

        // Volver atrás no puede inventar un cargo, un respaldo ni un límite del contrato entero: si ya hay datos nuevos, se para.
        // Quita FORCE mientras cuenta: con FORCE ni el propietario vería las filas de los demás Tenants.
        public const string SinDatosNuevos =
            """
            LOCK TABLE public."ContratosAcceso", public."ExcepcionesRequisito" IN ACCESS EXCLUSIVE MODE;
            ALTER TABLE ONLY public."ContratosAcceso" NO FORCE ROW LEVEL SECURITY;
            ALTER TABLE ONLY public."ExcepcionesRequisito" NO FORCE ROW LEVEL SECURITY;
            DO $sin_datos$
            BEGIN
                IF pg_catalog.row_security_active('public."ContratosAcceso"'::regclass)
                   OR pg_catalog.row_security_active('public."ExcepcionesRequisito"'::regclass) THEN
                    RAISE EXCEPTION 'La reversión tiene que ver los contratos y las excepciones de todos los Tenants.';
                END IF;
                IF EXISTS (SELECT 1 FROM public."ExcepcionesRequisito" WHERE "RespaldoReferenciadoId" IS NULL)
                   OR EXISTS (SELECT 1 FROM public."ContratosAcceso"
                               WHERE "ContratoGeneralId" IS NOT NULL OR "CupoTrabajadoresSubcontratista" IS NOT NULL
                                  OR "Nombre" IS NOT NULL) THEN
                    RAISE EXCEPTION 'Hay contratos generales o con nombre, límites por subcontratista o requisitos no exigidos en el alta: revertir los perdería.';
                END IF;
            END;
            $sin_datos$;
            ALTER TABLE ONLY public."ContratosAcceso" FORCE ROW LEVEL SECURITY;
            ALTER TABLE ONLY public."ExcepcionesRequisito" FORCE ROW LEVEL SECURITY;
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
                sql: "\"DocumentoRespaldoId\" <> '00000000-0000-0000-0000-000000000000' OR \"AutorizadoPorCargo\" = 'Sin indicar'");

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

            migrationBuilder.Sql(RespaldoOpcional);
            migrationBuilder.Sql(ContratoGeneralUnico);
            migrationBuilder.Sql(DecisionConLimites);
            migrationBuilder.Sql(FuncionLimitesSuperados);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(SinDatosNuevos);
            migrationBuilder.Sql("DROP FUNCTION public.app_inbound_tec_limites_superados(uuid, uuid[]);");
            migrationBuilder.Sql(AcotaDecisionesYRequerimientosInbound.DecisionAcotada);
            migrationBuilder.Sql("ALTER TABLE public.\"ContratosAcceso\" DROP CONSTRAINT \"EX_ContratosAcceso_GeneralUnicoPorCentro\";");

            migrationBuilder.Sql(RespaldoObligatorio);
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

            migrationBuilder.AddCheckConstraint(
                name: "CK_ContratosAcceso_MotivoSiHayCupo",
                table: "ContratosAcceso",
                sql: "(\"CupoTrabajadores\" IS NULL AND \"CupoSubcontratas\" IS NULL) = (\"MotivoCupo\" IS NULL) AND (\"MotivoCupo\" IS NULL OR \"MotivoCupo\" ~ '[^[:space:]]')");
        }
    }
}
