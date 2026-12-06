using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>
    /// Esquema de B15b-5 (decisión del 2026-12-05, «retirar con fecha, sin borrado»): un ajuste de requisito del contrato de
    /// acceso y una Actividad del contrato se retiran con fecha y sin borrar, de modo que el estado a una fecha se puede
    /// reconstruir. Lo ya vivido es inmutable (D-1, opción a). Solo esquema: el comportamiento del dominio y los Commands van
    /// después.
    /// <para>
    /// <b>Ajustes</b> (<c>AjustesRequisitoContrato</c>). Columnas de anulación (<c>AnuladoEnUtc</c>, <c>AnuladoPorUsuarioId</c>,
    /// <c>MotivoAnulacion</c>), que van juntas y con motivo (CHECK). Las dos restricciones de exclusión de
    /// <c>AnadeEsquemaRequisitosB15</c> se rehacen sin contar los anulados. El runtime recibe UPDATE de las tres columnas. El
    /// disparador <c>TR_AjustesRequisitoContrato_RetirarConFecha</c>, para cualquier rol y con el día de negocio de
    /// Europe/Madrid como la lectura X-2: el ajuste nace sin anular; solo se anula uno que empieza después de hoy, y anular no
    /// cambia nada más; lo anulado ya no cambia; en uno ya empezado solo se mueve el fin, nunca a antes de hoy, y el de uno ya
    /// acabado tampoco (sus días ya están vividos); valores, motivo e inicio de uno empezado no cambian. Un ajuste futuro se
    /// edita, pero su inicio sigue después de hoy (el mismo umbral que la anulación). La anulación lleva la hora en que se
    /// escribe: <c>AnuladoEnUtc</c> dentro de <c>now()</c> ± 5 minutos. La copia del nivel del requisito, que mantiene la FK con
    /// <c>ON UPDATE CASCADE</c>, siempre pasa. Con qué inicio se da de alta un ajuste no lo mira la base: lo comprueba el
    /// Command.
    /// </para>
    /// <para>
    /// <b>Actividades</b> (<c>ActividadesContrato</c>). Periodo <c>[VigenteDesde, VigenteHasta]</c> (inicio nulo: desde el inicio
    /// del contrato) y cierre (<c>CerradaEnUtc</c>, <c>CerradaPorUsuarioId</c>, <c>MotivoCierre</c>); cerrada sin fin es una
    /// Actividad anulada, que no vale ningún día. CHECK: el cierre va completo y con motivo, un fin exige cierre y el fin no es
    /// anterior al inicio. El índice único (contrato, Actividad) pasa a no único y entra una exclusión por periodo que no cuenta
    /// las anuladas: relaja una unicidad que hoy nadie escribe, porque una Actividad cerrada se puede volver a añadir con otro
    /// periodo. El runtime recibe UPDATE del fin, del cierre y de <c>Version</c>. El disparador
    /// <c>TR_ActividadesContrato_CierreInmutable</c> (patrón de <c>AnadeAsignacionYCorteLecturaInbound</c>): nace abierta, solo
    /// cambia al cerrarse y el cierre se escribe una sola vez, con la hora en que se escribe (<c>CerradaEnUtc</c> dentro de
    /// <c>now()</c> ± 5 minutos). Ninguna regla sobre el fin con que se cierra (<c>VigenteHasta</c>): eso es D-2 y va en el
    /// Command.
    /// </para>
    /// <para>
    /// <b>Lectura del Tenant TEC</b> (<c>app_inbound_tec_requerimientos()</c>): el texto de
    /// <see cref="LecturaRequerimientosTecConInclusionesYEquivalencias"/> con tres cambios, cada uno sobre un fragmento que
    /// aparece una sola vez: una Actividad cuenta si no está anulada y está vigente hoy, y un «Modificar» o un «Incluir» cuenta
    /// si no está anulado. Sin columnas nuevas; se borra y se crea con los mismos privilegios, como la X-2.
    /// </para>
    /// <para>
    /// <b>Ranura anterior.</b> Compatible mientras drena: nadie escribe hoy estas tablas, las columnas nuevas admiten nulo y los
    /// nulos reproducen el comportamiento de hoy. <b>Down</b> simétrico: devuelve la función a la definición de la X-2, quita
    /// disparadores, privilegios y exclusiones nuevas, rehace las exclusiones y el índice único de antes y borra las columnas.
    /// Antes se niega, con un rol que evite la RLS para ver todos los Tenants, si hay un ajuste anulado o una Actividad con
    /// periodo o cierre: sin esas columnas volverían a contar todos los días, y un «Modificar» anulado que relajara un requisito
    /// volvería a relajarlo.
    /// </para>
    /// </summary>
    public partial class RetirarConFechaAjustesYActividadesContrato : Migration
    {
        private const string ActividadDelContrato = "AND ac.\"ActividadId\" = p.\"ActividadId\" AND NOT ac.\"EstaEliminado\"))";

        private const string ActividadDelContratoVigenteHoy =
            """
            AND ac."ActividadId" = p."ActividadId" AND NOT ac."EstaEliminado"
                                                   AND (ac."CerradaEnUtc" IS NULL OR ac."VigenteHasta" IS NOT NULL)
                                                   AND (ac."VigenteDesde" IS NULL OR ac."VigenteDesde" <= v_hoy)
                                                   AND (ac."VigenteHasta" IS NULL OR v_hoy <= ac."VigenteHasta")))
            """;

        private const string Modificar = "AND a.\"Clase\" = 'Modificar' AND a.\"RequisitoId\" = r.\"Id\" AND NOT a.\"EstaEliminado\"";

        private const string Incluir = "AND NOT ai.\"EstaEliminado\"";

        private const string SinAnular = " AND {0}.\"AnuladoEnUtc\" IS NULL";

        /// <summary>El Up de la función: la definición de la X-2 con las Actividades vigentes hoy y sin los ajustes anulados.</summary>
        public static readonly string RedefineFuncionRequerimientosTec = UnaSolaVez(UnaSolaVez(UnaSolaVez(
                    LecturaRequerimientosTecConInclusionesYEquivalencias.RedefineFuncionRequerimientosTec,
                    ActividadDelContrato, ActividadDelContratoVigenteHoy),
                Modificar, Modificar + string.Format(System.Globalization.CultureInfo.InvariantCulture, SinAnular, "a")),
            Incluir, Incluir + string.Format(System.Globalization.CultureInfo.InvariantCulture, SinAnular, "ai"));

        /// <summary>Ajustes: exclusiones sin los anulados, UPDATE de la anulación y el disparador de retirar con fecha.</summary>
        public const string AjustesRetirarConFecha =
            """
            ALTER TABLE public."AjustesRequisitoContrato" DROP CONSTRAINT "EX_AjustesRequisitoContrato_UnaModificacionVigente";
            ALTER TABLE public."AjustesRequisitoContrato" DROP CONSTRAINT "EX_AjustesRequisitoContrato_UnaInclusionVigente";
            ALTER TABLE public."AjustesRequisitoContrato"
                ADD CONSTRAINT "EX_AjustesRequisitoContrato_UnaModificacionVigente"
                EXCLUDE USING gist ("TenantId" WITH =, "ContratoAccesoId" WITH =, "RequisitoId" WITH =,
                                    daterange("VigenteDesde", "VigenteHasta", '[]') WITH &&)
                WHERE ("Clase" = 'Modificar' AND "AnuladoEnUtc" IS NULL);
            ALTER TABLE public."AjustesRequisitoContrato"
                ADD CONSTRAINT "EX_AjustesRequisitoContrato_UnaInclusionVigente"
                EXCLUDE USING gist ("TenantId" WITH =, "ContratoAccesoId" WITH =, "TipoDocumentoId" WITH =,
                                    daterange("VigenteDesde", "VigenteHasta", '[]') WITH &&)
                WHERE ("Clase" = 'Incluir' AND "AnuladoEnUtc" IS NULL);
            GRANT UPDATE ("AnuladoEnUtc", "AnuladoPorUsuarioId", "MotivoAnulacion")
                ON TABLE public."AjustesRequisitoContrato" TO cae_app_runtime;

            CREATE FUNCTION public.ajuste_requisito_contrato_retirar_con_fecha() RETURNS trigger
                LANGUAGE plpgsql
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
            DECLARE
                v_hoy date := (pg_catalog.now() AT TIME ZONE 'Europe/Madrid')::date;
                v_antes public."AjustesRequisitoContrato";
                v_resto public."AjustesRequisitoContrato";
            BEGIN
                IF TG_OP = 'INSERT' THEN
                    IF NEW."AnuladoEnUtc" IS NOT NULL OR NEW."AnuladoPorUsuarioId" IS NOT NULL OR NEW."MotivoAnulacion" IS NOT NULL THEN
                        RAISE EXCEPTION 'El ajuste % nace sin anular: la anulación es su transición, no un dato del alta.', NEW."Id"
                            USING ERRCODE = 'check_violation';
                    END IF;
                    RETURN NEW;
                END IF;
                -- La copia del nivel del requisito la mantiene la FK con ON UPDATE CASCADE: no es una edición del ajuste.
                v_antes := OLD;
                v_resto := NEW;
                v_resto."NivelOrigenRequisito" := OLD."NivelOrigenRequisito";
                IF v_resto IS NOT DISTINCT FROM v_antes THEN
                    RETURN NEW;
                END IF;
                IF OLD."AnuladoEnUtc" IS NOT NULL THEN
                    RAISE EXCEPTION 'El ajuste % está anulado: la fila ya no cambia.', OLD."Id"
                        USING ERRCODE = 'check_violation';
                END IF;
                v_resto."Version" := OLD."Version";
                IF NEW."AnuladoEnUtc" IS NOT NULL THEN
                    IF OLD."VigenteDesde" <= v_hoy THEN
                        RAISE EXCEPTION 'El ajuste % ya ha empezado: solo se anula uno que empieza después de hoy; uno empezado se acaba.', OLD."Id"
                            USING ERRCODE = 'check_violation';
                    END IF;
                    IF NEW."AnuladoEnUtc" NOT BETWEEN pg_catalog.now() - interval '5 minutes' AND pg_catalog.now() + interval '5 minutes' THEN
                        RAISE EXCEPTION 'La anulación del ajuste % lleva la hora en que se escribe (now() ± 5 minutos), no otra.', OLD."Id"
                            USING ERRCODE = 'check_violation';
                    END IF;
                    v_resto."AnuladoEnUtc" := NULL;
                    v_resto."AnuladoPorUsuarioId" := NULL;
                    v_resto."MotivoAnulacion" := NULL;
                    IF v_resto IS DISTINCT FROM v_antes THEN
                        RAISE EXCEPTION 'Anular el ajuste % no cambia nada más.', OLD."Id"
                            USING ERRCODE = 'check_violation';
                    END IF;
                    RETURN NEW;
                END IF;
                IF OLD."VigenteDesde" > v_hoy THEN
                    -- Un ajuste futuro se edita, pero sigue siendo futuro: llevar su inicio a hoy o antes escribiría días ya vividos.
                    IF NEW."VigenteDesde" <= v_hoy THEN
                        RAISE EXCEPTION 'El ajuste % aún no ha empezado: su inicio solo se mueve a otro día después de hoy.', OLD."Id"
                            USING ERRCODE = 'check_violation';
                    END IF;
                    RETURN NEW;
                END IF;
                v_resto."VigenteHasta" := OLD."VigenteHasta";
                IF v_resto IS DISTINCT FROM v_antes THEN
                    RAISE EXCEPTION 'El ajuste % ya ha empezado: lo vivido no cambia y solo se mueve su fin.', OLD."Id"
                        USING ERRCODE = 'check_violation';
                END IF;
                IF NEW."VigenteHasta" IS DISTINCT FROM OLD."VigenteHasta" THEN
                    IF OLD."VigenteHasta" < v_hoy THEN
                        RAISE EXCEPTION 'El ajuste % ya acabó: su fin no cambia.', OLD."Id"
                            USING ERRCODE = 'check_violation';
                    END IF;
                    IF NEW."VigenteHasta" < v_hoy THEN
                        RAISE EXCEPTION 'El fin del ajuste % no se mueve a antes de hoy.', OLD."Id"
                            USING ERRCODE = 'check_violation';
                    END IF;
                END IF;
                RETURN NEW;
            END;
            $$;
            CREATE TRIGGER "TR_AjustesRequisitoContrato_RetirarConFecha" BEFORE INSERT OR UPDATE ON public."AjustesRequisitoContrato" FOR EACH ROW EXECUTE FUNCTION public.ajuste_requisito_contrato_retirar_con_fecha();
            """;

        /// <summary>Actividades: exclusión por periodo sin las anuladas, UPDATE del fin y del cierre y el disparador del cierre.</summary>
        public const string ActividadesRetirarConFecha =
            """
            ALTER TABLE public."ActividadesContrato"
                ADD CONSTRAINT "EX_ActividadesContrato_UnaVigentePorActividad"
                EXCLUDE USING gist ("TenantId" WITH =, "ContratoAccesoId" WITH =, "ActividadId" WITH =,
                                    daterange("VigenteDesde", "VigenteHasta", '[]') WITH &&)
                WHERE ("CerradaEnUtc" IS NULL OR "VigenteHasta" IS NOT NULL);
            GRANT UPDATE ("VigenteHasta", "CerradaEnUtc", "CerradaPorUsuarioId", "MotivoCierre", "Version")
                ON TABLE public."ActividadesContrato" TO cae_app_runtime;

            CREATE FUNCTION public.actividad_contrato_cierre_inmutable() RETURNS trigger
                LANGUAGE plpgsql
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
            DECLARE
                v_antes public."ActividadesContrato";
                v_resto public."ActividadesContrato";
            BEGIN
                IF TG_OP = 'INSERT' THEN
                    IF NEW."CerradaEnUtc" IS NOT NULL OR NEW."CerradaPorUsuarioId" IS NOT NULL OR NEW."MotivoCierre" IS NOT NULL
                       OR NEW."VigenteHasta" IS NOT NULL THEN
                        RAISE EXCEPTION 'La Actividad % del contrato nace abierta: el cierre es su transición, no un dato del alta.', NEW."Id"
                            USING ERRCODE = 'check_violation';
                    END IF;
                    RETURN NEW;
                END IF;
                v_antes := OLD;
                v_resto := NEW;
                IF OLD."CerradaEnUtc" IS NOT NULL THEN
                    IF v_resto IS DISTINCT FROM v_antes THEN
                        RAISE EXCEPTION 'La Actividad % del contrato está cerrada: el cierre se escribe una sola vez y la fila ya no cambia.', OLD."Id"
                            USING ERRCODE = 'check_violation';
                    END IF;
                    RETURN NEW;
                END IF;
                v_resto."VigenteHasta" := OLD."VigenteHasta";
                v_resto."CerradaEnUtc" := OLD."CerradaEnUtc";
                v_resto."CerradaPorUsuarioId" := OLD."CerradaPorUsuarioId";
                v_resto."MotivoCierre" := OLD."MotivoCierre";
                v_resto."Version" := OLD."Version";
                IF v_resto IS DISTINCT FROM v_antes THEN
                    RAISE EXCEPTION 'La Actividad % del contrato solo cambia al cerrarse: lo demás no se reescribe.', OLD."Id"
                        USING ERRCODE = 'check_violation';
                END IF;
                IF NEW."CerradaEnUtc" NOT BETWEEN pg_catalog.now() - interval '5 minutes' AND pg_catalog.now() + interval '5 minutes' THEN
                    RAISE EXCEPTION 'El cierre de la Actividad % del contrato lleva la hora en que se escribe (now() ± 5 minutos), no otra.', OLD."Id"
                        USING ERRCODE = 'check_violation';
                END IF;
                RETURN NEW;
            END;
            $$;
            CREATE TRIGGER "TR_ActividadesContrato_CierreInmutable" BEFORE INSERT OR UPDATE ON public."ActividadesContrato" FOR EACH ROW EXECUTE FUNCTION public.actividad_contrato_cierre_inmutable();
            """;

        /// <summary>El Down de las dos tablas: lo que dejó <c>AnadeEsquemaRequisitosB15</c>, sin disparadores ni privilegios nuevos.</summary>
        public const string DeshaceRetirarConFecha =
            """
            DO $$
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                    RAISE EXCEPTION 'El Down de B15b-5 necesita un rol que evite la RLS: tiene que ver las filas de todos los Tenants.';
                END IF;
                IF EXISTS (SELECT 1 FROM public."AjustesRequisitoContrato" WHERE "AnuladoEnUtc" IS NOT NULL)
                   OR EXISTS (SELECT 1 FROM public."ActividadesContrato"
                               WHERE "CerradaEnUtc" IS NOT NULL OR "VigenteDesde" IS NOT NULL) THEN
                    RAISE EXCEPTION 'Hay ajustes anulados o Actividades con periodo o cierre: sin estas columnas volverían a contar todos los días. Resuélvelos antes del Down.';
                END IF;
            END
            $$;
            DROP TRIGGER "TR_ActividadesContrato_CierreInmutable" ON public."ActividadesContrato";
            DROP FUNCTION public.actividad_contrato_cierre_inmutable();
            REVOKE UPDATE ("VigenteHasta", "CerradaEnUtc", "CerradaPorUsuarioId", "MotivoCierre", "Version")
                ON TABLE public."ActividadesContrato" FROM cae_app_runtime;
            ALTER TABLE public."ActividadesContrato" DROP CONSTRAINT "EX_ActividadesContrato_UnaVigentePorActividad";

            DROP TRIGGER "TR_AjustesRequisitoContrato_RetirarConFecha" ON public."AjustesRequisitoContrato";
            DROP FUNCTION public.ajuste_requisito_contrato_retirar_con_fecha();
            REVOKE UPDATE ("AnuladoEnUtc", "AnuladoPorUsuarioId", "MotivoAnulacion")
                ON TABLE public."AjustesRequisitoContrato" FROM cae_app_runtime;
            ALTER TABLE public."AjustesRequisitoContrato" DROP CONSTRAINT "EX_AjustesRequisitoContrato_UnaModificacionVigente";
            ALTER TABLE public."AjustesRequisitoContrato" DROP CONSTRAINT "EX_AjustesRequisitoContrato_UnaInclusionVigente";
            ALTER TABLE public."AjustesRequisitoContrato"
                ADD CONSTRAINT "EX_AjustesRequisitoContrato_UnaModificacionVigente"
                EXCLUDE USING gist ("TenantId" WITH =, "ContratoAccesoId" WITH =, "RequisitoId" WITH =,
                                    daterange("VigenteDesde", "VigenteHasta", '[]') WITH &&)
                WHERE ("Clase" = 'Modificar');
            ALTER TABLE public."AjustesRequisitoContrato"
                ADD CONSTRAINT "EX_AjustesRequisitoContrato_UnaInclusionVigente"
                EXCLUDE USING gist ("TenantId" WITH =, "ContratoAccesoId" WITH =, "TipoDocumentoId" WITH =,
                                    daterange("VigenteDesde", "VigenteHasta", '[]') WITH &&)
                WHERE ("Clase" = 'Incluir');
            """;

        // Falla al aplicar, antes de tocar nada, si el texto de origen deja de tener exactamente una aparición: un reemplazo que
        // no hiciera nada dejaría al Tenant TEC leyendo Actividades cerradas o ajustes anulados.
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
            migrationBuilder.DropIndex(
                name: "IX_ActividadesContrato_TenantId_ContratoAccesoId_ActividadId",
                table: "ActividadesContrato");

            migrationBuilder.AddColumn<DateTime>(
                name: "AnuladoEnUtc",
                table: "AjustesRequisitoContrato",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "AnuladoPorUsuarioId",
                table: "AjustesRequisitoContrato",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "MotivoAnulacion",
                table: "AjustesRequisitoContrato",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "CerradaEnUtc",
                table: "ActividadesContrato",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "CerradaPorUsuarioId",
                table: "ActividadesContrato",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "MotivoCierre",
                table: "ActividadesContrato",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "VigenteDesde",
                table: "ActividadesContrato",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "VigenteHasta",
                table: "ActividadesContrato",
                type: "date",
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_AjustesRequisitoContrato_AnulacionCompleta",
                table: "AjustesRequisitoContrato",
                sql: "(\"AnuladoEnUtc\" IS NULL) = (\"AnuladoPorUsuarioId\" IS NULL) AND (\"AnuladoEnUtc\" IS NULL) = (\"MotivoAnulacion\" IS NULL) AND (\"MotivoAnulacion\" IS NULL OR btrim(\"MotivoAnulacion\") <> '')");

            migrationBuilder.CreateIndex(
                name: "IX_ActividadesContrato_TenantId_ContratoAccesoId_ActividadId",
                table: "ActividadesContrato",
                columns: new[] { "TenantId", "ContratoAccesoId", "ActividadId" });

            migrationBuilder.AddCheckConstraint(
                name: "CK_ActividadesContrato_CierreCompleto",
                table: "ActividadesContrato",
                sql: "(\"CerradaEnUtc\" IS NULL) = (\"CerradaPorUsuarioId\" IS NULL) AND (\"CerradaEnUtc\" IS NULL) = (\"MotivoCierre\" IS NULL) AND (\"MotivoCierre\" IS NULL OR btrim(\"MotivoCierre\") <> '')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ActividadesContrato_FinExigeCierre",
                table: "ActividadesContrato",
                sql: "\"VigenteHasta\" IS NULL OR \"CerradaEnUtc\" IS NOT NULL");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ActividadesContrato_Vigencia",
                table: "ActividadesContrato",
                sql: "\"VigenteHasta\" IS NULL OR \"VigenteDesde\" IS NULL OR \"VigenteHasta\" >= \"VigenteDesde\"");

            migrationBuilder.Sql(AjustesRetirarConFecha);
            migrationBuilder.Sql(ActividadesRetirarConFecha);
            migrationBuilder.Sql(RedefineFuncionRequerimientosTec);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(LecturaRequerimientosTecConInclusionesYEquivalencias.RedefineFuncionRequerimientosTec);
            migrationBuilder.Sql(DeshaceRetirarConFecha);

            migrationBuilder.DropCheckConstraint(
                name: "CK_AjustesRequisitoContrato_AnulacionCompleta",
                table: "AjustesRequisitoContrato");

            migrationBuilder.DropIndex(
                name: "IX_ActividadesContrato_TenantId_ContratoAccesoId_ActividadId",
                table: "ActividadesContrato");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ActividadesContrato_CierreCompleto",
                table: "ActividadesContrato");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ActividadesContrato_FinExigeCierre",
                table: "ActividadesContrato");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ActividadesContrato_Vigencia",
                table: "ActividadesContrato");

            migrationBuilder.DropColumn(
                name: "AnuladoEnUtc",
                table: "AjustesRequisitoContrato");

            migrationBuilder.DropColumn(
                name: "AnuladoPorUsuarioId",
                table: "AjustesRequisitoContrato");

            migrationBuilder.DropColumn(
                name: "MotivoAnulacion",
                table: "AjustesRequisitoContrato");

            migrationBuilder.DropColumn(
                name: "CerradaEnUtc",
                table: "ActividadesContrato");

            migrationBuilder.DropColumn(
                name: "CerradaPorUsuarioId",
                table: "ActividadesContrato");

            migrationBuilder.DropColumn(
                name: "MotivoCierre",
                table: "ActividadesContrato");

            migrationBuilder.DropColumn(
                name: "VigenteDesde",
                table: "ActividadesContrato");

            migrationBuilder.DropColumn(
                name: "VigenteHasta",
                table: "ActividadesContrato");

            migrationBuilder.CreateIndex(
                name: "IX_ActividadesContrato_TenantId_ContratoAccesoId_ActividadId",
                table: "ActividadesContrato",
                columns: new[] { "TenantId", "ContratoAccesoId", "ActividadId" },
                unique: true);
        }
    }
}
