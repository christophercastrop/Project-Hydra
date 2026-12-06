using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>
    /// Asignaciones confirmables (DECISION_LOG 2026-12-05), PR 1: el estado de confirmación de la asignación de un Trabajador
    /// del Tenant TEC a un contrato de acceso y el filtro C4 que hace que el Tenant TCE solo lea lo asignado y Confirmado.
    /// <para>
    /// <b>Esquema.</b> <c>Estado</c> (PendienteDeConfirmar, Confirmada o Rechazada) y <c>DecididaEnUtc</c>, nula si y solo si
    /// está pendiente. D1: las asignaciones que ya existen quedan Confirmada, con la decisión fechada en el instante de la
    /// migración; se rellenan con el DEFAULT volátil del ADD COLUMN (clock_timestamp, que reescribe la tabla y no deja el
    /// instante en attmissingval), sin UPDATE, así que ni el disparador de inmutabilidad ni la RLS intervienen. Después el DEFAULT de <c>Estado</c> pasa a PendienteDeConfirmar. Quién del Tenant TCE decidió no se guarda
    /// en la fila del Tenant TEC (P-4, D3): va a la auditoría del Tenant TCE. El índice UnaVigente deja fuera las Rechazadas.
    /// </para>
    /// <para>
    /// <b>Nadie del Tenant TEC se confirma.</b> El runtime conserva su INSERT de tabla y su UPDATE de solo las dos columnas de
    /// la retirada: no recibe UPDATE sobre <c>Estado</c> ni sobre <c>DecididaEnUtc</c>. El disparador rechaza, para cualquier
    /// rol, un alta que no nazca PendienteDeConfirmar y sin fecha de decisión, que una asignación ya decidida vuelva a
    /// pendiente y que una Rechazada pase a Confirmada: el rechazo no se deshace, la lectura solo se reabre con una asignación
    /// nueva. Confirmada → Rechazada queda permitida a propósito: la PR 2 (<c>AnadeDecisionAsignacionesTce</c>) decidió que
    /// el Tenant TCE puede rechazar después de confirmar, lo que corta la lectura C4 en el acto, así que este disparador no
    /// cambia. Las transiciones las escribe la función del Tenant TCE de esa migración, que corre como propietario.
    /// </para>
    /// <para>
    /// <b>C4.</b> <c>app_inbound_documentos_del_contrato</c> y el recuento de <c>app_inbound_autorizacion_del_contrato</c> exigen
    /// <c>Estado = 'Confirmada'</c>. Mismas firmas, retornos, propietario y privilegios (<c>CREATE OR REPLACE</c>).
    /// </para>
    /// <para>
    /// <b>Ranura anterior.</b> Su INSERT no nombra las columnas nuevas: toma el DEFAULT (pendiente, sin fecha) y el disparador lo
    /// acepta. Esa asignación no da lectura al Tenant TCE hasta que la confirme; el Tenant TEC sigue viendo sus requerimientos
    /// (D5). Su «Quién lee» cuenta también las pendientes hasta que la ranura nueva la sustituye.
    /// </para>
    /// </summary>
    public partial class AnadeEstadoConfirmacionAsignaciones : Migration
    {
        private const string Tabla = "AsignacionesTrabajadorContratoAcceso";

        public static readonly string DefaultYDisparador = (
            """
            ALTER TABLE public."AsignacionesTrabajadorContratoAcceso"
                ALTER COLUMN "Estado" SET DEFAULT 'PendienteDeConfirmar',
                ALTER COLUMN "DecididaEnUtc" DROP DEFAULT;

            """ + Disparador(conEstado: true)).ReplaceLineEndings("\n");

        public static readonly string FiltroC4 =
            (DocumentosDelContrato(soloConfirmadas: true) + AutorizacionDelContrato(soloConfirmadas: true)).ReplaceLineEndings("\n");

        // Revertir quitaría el estado: una asignación vigente pendiente o rechazada volvería a dar lectura al Tenant TCE. Se
        // niega si hay alguna; las retiradas no dan lectura en ningún caso. Con RLS forzada, exige un rol que la evite.
        public static readonly string NegarDownConAsignacionesSinConfirmar =
            """
            LOCK TABLE public."AsignacionesTrabajadorContratoAcceso" IN SHARE ROW EXCLUSIVE MODE;
            DO $migracion$
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles
                                WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                    RAISE EXCEPTION 'AnadeEstadoConfirmacionAsignaciones no se revierte con el rol %: no evita la RLS y no vería las asignaciones sin confirmar.', current_user;
                END IF;
                IF EXISTS (SELECT 1 FROM public."AsignacionesTrabajadorContratoAcceso"
                            WHERE "RetiradaEnUtc" IS NULL AND "Estado" <> 'Confirmada') THEN
                    RAISE EXCEPTION 'AnadeEstadoConfirmacionAsignaciones no se revierte: hay asignaciones vigentes sin confirmar por el Tenant TCE, y revertir les daría lectura.';
                END IF;
            END
            $migracion$;
            """.ReplaceLineEndings("\n");

        public static readonly string RestauraSinEstado =
            (Disparador(conEstado: false) + DocumentosDelContrato(soloConfirmadas: false) + AutorizacionDelContrato(soloConfirmadas: false))
            .ReplaceLineEndings("\n");

        // El disparador de AnadeAsignacionYCorteLecturaInbound, con las reglas del estado cuando conEstado: nace pendiente, no
        // vuelve a pendiente y una Rechazada no pasa a Confirmada. Confirmada → Rechazada se permite (lo decidió la PR 2).
        private static string Disparador(bool conEstado) =>
            $$"""
            CREATE OR REPLACE FUNCTION public.asignacion_trabajador_contrato_inmutable() RETURNS trigger
                LANGUAGE plpgsql
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
            BEGIN
                IF TG_OP = 'INSERT' THEN
                    IF NEW."RetiradaEnUtc" IS NOT NULL OR NEW."RetiradaPorUsuarioId" IS NOT NULL THEN
                        RAISE EXCEPTION 'La asignación % nace vigente: la retirada es su transición, no un dato del alta.', NEW."Id"
                            USING ERRCODE = 'check_violation';
                    END IF;{{(conEstado ? """

                    IF NEW."Estado" IS DISTINCT FROM 'PendienteDeConfirmar' OR NEW."DecididaEnUtc" IS NOT NULL THEN
                        RAISE EXCEPTION 'La asignación % nace pendiente de confirmar: la confirma o la rechaza el Tenant TCE, no quien la da de alta.', NEW."Id"
                            USING ERRCODE = 'check_violation';
                    END IF;
""" : "")}}
                    RETURN NEW;
                END IF;
                IF OLD."RetiradaEnUtc" IS NOT NULL THEN
                    RAISE EXCEPTION 'La asignación % está retirada: la fila ya no cambia.', OLD."Id"
                        USING ERRCODE = 'check_violation';
                END IF;
                IF NEW."Id" IS DISTINCT FROM OLD."Id"
                   OR NEW."TenantId" IS DISTINCT FROM OLD."TenantId"
                   OR NEW."TenantTceId" IS DISTINCT FROM OLD."TenantTceId"
                   OR NEW."ContratoAccesoId" IS DISTINCT FROM OLD."ContratoAccesoId"
                   OR NEW."CentroId" IS DISTINCT FROM OLD."CentroId"
                   OR NEW."TrabajadorId" IS DISTINCT FROM OLD."TrabajadorId"
                   OR NEW."AsignadaPorUsuarioId" IS DISTINCT FROM OLD."AsignadaPorUsuarioId"
                   OR NEW."AsignadaEnUtc" IS DISTINCT FROM OLD."AsignadaEnUtc"
                THEN
                    RAISE EXCEPTION 'La asignación % no cambia lo que asignó: se retira y se asigna otra vez.', OLD."Id"
                        USING ERRCODE = 'check_violation';
                END IF;{{(conEstado ? """

                IF OLD."Estado" <> 'PendienteDeConfirmar' AND NEW."Estado" = 'PendienteDeConfirmar' THEN
                    RAISE EXCEPTION 'La asignación % ya está decidida por el Tenant TCE: no vuelve a pendiente.', OLD."Id"
                        USING ERRCODE = 'check_violation';
                END IF;
                IF OLD."Estado" = 'Rechazada' AND NEW."Estado" = 'Confirmada' THEN
                    RAISE EXCEPTION 'La asignación % está rechazada por el Tenant TCE: no se reabre la lectura, se asigna otra vez.', OLD."Id"
                        USING ERRCODE = 'check_violation';
                END IF;
""" : "")}}
                RETURN NEW;
            END;
            $$;

            """;

        // Cuerpo vigente de AnadeAsignacionYCorteLecturaInbound, con el filtro de estado cuando soloConfirmadas.
        private static string DocumentosDelContrato(bool soloConfirmadas) =>
            $$"""
            CREATE OR REPLACE FUNCTION public.app_inbound_documentos_del_contrato(p_tenant uuid, p_lector uuid, p_contrato uuid, p_centro uuid)
                RETURNS SETOF uuid
                LANGUAGE sql STABLE
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
              SELECT d."Id"
                FROM public."Documentos" d
                JOIN public."TiposDocumento" td ON td."TenantId" = d."TenantId" AND td."Id" = d."TipoDocumentoId"
               WHERE d."TenantId" = p_tenant
                 AND NOT d."EstaEliminado"
                 AND d."AnonimizadoEnUtc" IS NULL
                 AND d."SustituidoEnUtc" IS NULL
                 AND (td."Sensibilidad" <> 'CategoriaEspecialSalud' OR td."SoloConclusionAptitud")
                 AND ((d."EmpresaId" IS NOT NULL
                       AND EXISTS (SELECT 1 FROM public."Empresas" e
                                    WHERE e."TenantId" = p_tenant AND e."Id" = d."EmpresaId"
                                      AND e."EsPropia" AND NOT e."EstaEliminado")
                       AND (SELECT count(*) FROM public."Empresas" e2
                             WHERE e2."TenantId" = p_tenant AND e2."EsPropia" AND NOT e2."EstaEliminado") = 1)
                      OR (d."TrabajadorId" IS NOT NULL
                          AND EXISTS (SELECT 1 FROM public."AsignacionesTrabajadorContratoAcceso" a
                                        JOIN public."Trabajadores" t ON t."TenantId" = a."TenantId" AND t."Id" = a."TrabajadorId"
                                       WHERE a."TenantId" = p_tenant AND a."TenantTceId" = p_lector
                                         AND a."ContratoAccesoId" = p_contrato AND a."CentroId" = p_centro
                                         AND a."RetiradaEnUtc" IS NULL{{(soloConfirmadas ? "\n                                         AND a.\"Estado\" = 'Confirmada'" : "")}}
                                         AND a."TrabajadorId" = d."TrabajadorId"
                                         AND NOT t."EstaEliminado" AND t."AnonimizadoEnUtc" IS NULL)));
            $$;

            """;

        // Cuerpo vigente de AnadeAsignacionYCorteLecturaInbound (con la guardia de FalloCerradoLecturaInbound justo tras el
        // BEGIN), con el filtro de estado en el recuento cuando soloConfirmadas.
        private static string AutorizacionDelContrato(bool soloConfirmadas) =>
            $$"""
            CREATE OR REPLACE FUNCTION public.app_inbound_autorizacion_del_contrato(p_contrato uuid)
                RETURNS TABLE("AutorizacionId" uuid, "VigenciaDesde" date, "VigenciaHasta" date, "Revocada" boolean,
                              "VigenteHoy" boolean, "IncluyeDocumentosEmpresa" boolean, "Trabajadores" integer)
                LANGUAGE plpgsql SECURITY DEFINER
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
            #variable_conflict use_column
            DECLARE
                v_lector uuid;
                v_hoy date;
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles
                                WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                    RAISE EXCEPTION 'El rol % no evita la RLS: la lectura Inbound no puede comprobar los datos del Tenant propietario', current_user;
                END IF;
                IF NOT COALESCE(public.app_ctx_valido(), false) OR public.app_ctx_tenant_id() IS NULL OR public.app_ctx_usuario_id() IS NULL THEN
                    RAISE EXCEPTION 'Sin contexto firmado con Tenant y usuario: no se lee nada de otro Tenant.' USING ERRCODE = '42501';
                END IF;
                v_lector := public.app_ctx_tenant_id();
                v_hoy := (pg_catalog.now() AT TIME ZONE 'Europe/Madrid')::date;
                RETURN QUERY
                    SELECT c."Id", c."FechaInicio", NULL::date, false, true, true,
                           (SELECT pg_catalog.count(*)::integer FROM public."AsignacionesTrabajadorContratoAcceso" a
                              JOIN public."Trabajadores" t ON t."TenantId" = a."TenantId" AND t."Id" = a."TrabajadorId"
                             WHERE a."TenantId" = l.tenant_contratista AND a."TenantTceId" = v_lector
                               AND a."ContratoAccesoId" = p_contrato AND a."CentroId" = l.centro_id
                               AND a."RetiradaEnUtc" IS NULL{{(soloConfirmadas ? "\n                               AND a.\"Estado\" = 'Confirmada'" : "")}}
                               AND NOT t."EstaEliminado" AND t."AnonimizadoEnUtc" IS NULL)
                      FROM public.app_inbound_lectura_del_contrato(v_lector, p_contrato, v_hoy) l
                      JOIN public."ContratosAcceso" c ON c."TenantId" = v_lector AND c."Id" = p_contrato;
            END;
            $$;

            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // D1: las filas que ya existen nacen Confirmada, decididas en el instante de la migración (DEFAULT del ADD COLUMN).
            //
            // El DEFAULT de DecididaEnUtc es volátil (clock_timestamp) a propósito, como en AnadeCaducidadClavesApi: con uno
            // estable como now(), PostgreSQL no reescribe la tabla y guarda el instante de la migración como valor ausente del
            // catálogo (pg_attribute.attmissingval). Ese valor sería distinto en cada base migrada —el clon de la plantilla de
            // pruebas y una base migrada después dejarían de coincidir— y quedaría en el catálogo aunque luego se quite el
            // DEFAULT. Con uno volátil la tabla se reescribe y cada fila existente recibe su valor en ella: un instante tomado
            // durante la migración, sin UPDATE, así que ni el disparador de inmutabilidad (una reescritura de ALTER TABLE no
            // dispara disparadores de fila) ni la RLS intervienen. Las filas no comparten el mismo instante al microsegundo.
            // El ACCESS EXCLUSIVE del ADD COLUMN, que dura hasta el commit, se alarga con la reescritura y sus índices.
            migrationBuilder.AddColumn<string>(
                name: "Estado",
                table: Tabla,
                type: "character varying(20)",
                maxLength: 20,
                nullable: false,
                defaultValue: "Confirmada");

            migrationBuilder.AddColumn<DateTime>(
                name: "DecididaEnUtc",
                table: Tabla,
                type: "timestamp with time zone",
                nullable: true,
                defaultValueSql: "clock_timestamp()");

            migrationBuilder.Sql(DefaultYDisparador);

            migrationBuilder.AddCheckConstraint(
                name: "CK_AsignacionesTrabajadorContrato_DecisionEntera",
                table: Tabla,
                sql: "(\"DecididaEnUtc\" IS NULL) = (\"Estado\" = 'PendienteDeConfirmar')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_AsignacionesTrabajadorContrato_Estado",
                table: Tabla,
                sql: "\"Estado\" IN ('PendienteDeConfirmar', 'Confirmada', 'Rechazada')");

            migrationBuilder.DropIndex(
                name: "IX_AsignacionesTrabajadorContrato_UnaVigente",
                table: Tabla);

            migrationBuilder.CreateIndex(
                name: "IX_AsignacionesTrabajadorContrato_UnaVigente",
                table: Tabla,
                columns: new[] { "TenantId", "ContratoAccesoId", "TrabajadorId" },
                unique: true,
                filter: "\"RetiradaEnUtc\" IS NULL AND \"Estado\" <> 'Rechazada'");

            migrationBuilder.Sql(FiltroC4);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(NegarDownConAsignacionesSinConfirmar);

            migrationBuilder.Sql(RestauraSinEstado);

            migrationBuilder.DropIndex(
                name: "IX_AsignacionesTrabajadorContrato_UnaVigente",
                table: Tabla);

            migrationBuilder.DropCheckConstraint(
                name: "CK_AsignacionesTrabajadorContrato_DecisionEntera",
                table: Tabla);

            migrationBuilder.DropCheckConstraint(
                name: "CK_AsignacionesTrabajadorContrato_Estado",
                table: Tabla);

            migrationBuilder.DropColumn(
                name: "DecididaEnUtc",
                table: Tabla);

            migrationBuilder.DropColumn(
                name: "Estado",
                table: Tabla);

            migrationBuilder.CreateIndex(
                name: "IX_AsignacionesTrabajadorContrato_UnaVigente",
                table: Tabla,
                columns: new[] { "TenantId", "ContratoAccesoId", "TrabajadorId" },
                unique: true,
                filter: "\"RetiradaEnUtc\" IS NULL");
        }
    }
}
