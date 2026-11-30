using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>
    /// B-09a (CA-22, D-5): consentimiento único del Tenant TEC, su confirmación y su revocación por Tenant TCE, y la función con
    /// la que el Tenant TCE sabe quién le deja leer. Solo añade: <c>AutorizacionesLecturaDocumental</c> la retira una PR posterior (B9-4).
    /// </summary>
    public partial class AnadeConsentimientoLecturaDocumental : Migration
    {
        public const string Seguridad =
            """
            ALTER TABLE public."ConsentimientosLecturaDocumental" ENABLE ROW LEVEL SECURITY;
            ALTER TABLE ONLY public."ConsentimientosLecturaDocumental" FORCE ROW LEVEL SECURITY;
            CREATE POLICY aislamiento_tenant ON public."ConsentimientosLecturaDocumental"
                USING ("TenantId" = (SELECT public.app_ctx_tenant_id()))
                WITH CHECK ("TenantId" = (SELECT public.app_ctx_tenant_id()));
            REVOKE ALL ON TABLE public."ConsentimientosLecturaDocumental" FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
            GRANT SELECT, INSERT ON TABLE public."ConsentimientosLecturaDocumental" TO cae_app_runtime;
            GRANT UPDATE ("RevocadoPorUsuarioId", "RevocadoEnUtc") ON TABLE public."ConsentimientosLecturaDocumental" TO cae_app_runtime;
            GRANT SELECT ON TABLE public."ConsentimientosLecturaDocumental" TO cae_app_soporte;

            ALTER TABLE public."RevocacionesLecturaTenantTce" ENABLE ROW LEVEL SECURITY;
            ALTER TABLE ONLY public."RevocacionesLecturaTenantTce" FORCE ROW LEVEL SECURITY;
            CREATE POLICY aislamiento_tenant ON public."RevocacionesLecturaTenantTce"
                USING ("TenantId" = (SELECT public.app_ctx_tenant_id()))
                WITH CHECK ("TenantId" = (SELECT public.app_ctx_tenant_id()));
            REVOKE ALL ON TABLE public."RevocacionesLecturaTenantTce" FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
            GRANT SELECT, INSERT ON TABLE public."RevocacionesLecturaTenantTce" TO cae_app_runtime;
            GRANT UPDATE ("RestablecidaPorUsuarioId", "RestablecidaEnUtc") ON TABLE public."RevocacionesLecturaTenantTce" TO cae_app_runtime;
            GRANT SELECT ON TABLE public."RevocacionesLecturaTenantTce" TO cae_app_soporte;

            ALTER TABLE public."ConfirmacionesTenantTce" ENABLE ROW LEVEL SECURITY;
            ALTER TABLE ONLY public."ConfirmacionesTenantTce" FORCE ROW LEVEL SECURITY;
            CREATE POLICY aislamiento_tenant ON public."ConfirmacionesTenantTce"
                USING ("TenantId" = (SELECT public.app_ctx_tenant_id()))
                WITH CHECK ("TenantId" = (SELECT public.app_ctx_tenant_id()));
            REVOKE ALL ON TABLE public."ConfirmacionesTenantTce" FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
            GRANT SELECT, INSERT ON TABLE public."ConfirmacionesTenantTce" TO cae_app_runtime;
            GRANT UPDATE ("SustituidaPorUsuarioId", "SustituidaEnUtc") ON TABLE public."ConfirmacionesTenantTce" TO cae_app_runtime;
            GRANT SELECT ON TABLE public."ConfirmacionesTenantTce" TO cae_app_soporte;

            CREATE FUNCTION public.consentimiento_lectura_inmutable() RETURNS trigger
                LANGUAGE plpgsql
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
            BEGIN
                IF TG_OP = 'INSERT' THEN
                    IF NEW."RevocadoEnUtc" IS NOT NULL OR NEW."RevocadoPorUsuarioId" IS NOT NULL THEN
                        RAISE EXCEPTION 'El consentimiento de lectura % nace sin revocar: la revocación es su transición, no un dato del alta.', NEW."Id"
                            USING ERRCODE = 'check_violation';
                    END IF;
                    RETURN NEW;
                END IF;
                IF OLD."RevocadoEnUtc" IS NOT NULL THEN
                    RAISE EXCEPTION 'El consentimiento de lectura % está revocado: la revocación es definitiva y la fila ya no cambia.', OLD."Id"
                        USING ERRCODE = 'check_violation';
                END IF;
                IF NEW."Id" IS DISTINCT FROM OLD."Id"
                   OR NEW."TenantId" IS DISTINCT FROM OLD."TenantId"
                   OR NEW."OtorgadoPorUsuarioId" IS DISTINCT FROM OLD."OtorgadoPorUsuarioId"
                   OR NEW."OtorgadoEnUtc" IS DISTINCT FROM OLD."OtorgadoEnUtc"
                   OR NEW."VersionTexto" IS DISTINCT FROM OLD."VersionTexto"
                THEN
                    RAISE EXCEPTION 'El consentimiento de lectura % no cambia lo que se aceptó: se revoca y se consiente otra vez.', OLD."Id"
                        USING ERRCODE = 'check_violation';
                END IF;
                RETURN NEW;
            END;
            $$;

            CREATE FUNCTION public.revocacion_lectura_tce_inmutable() RETURNS trigger
                LANGUAGE plpgsql
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
            BEGIN
                IF TG_OP = 'INSERT' THEN
                    IF NEW."RestablecidaEnUtc" IS NOT NULL OR NEW."RestablecidaPorUsuarioId" IS NOT NULL THEN
                        RAISE EXCEPTION 'La revocación de lectura % nace vigente: el restablecimiento es su transición, no un dato del alta.', NEW."Id"
                            USING ERRCODE = 'check_violation';
                    END IF;
                    RETURN NEW;
                END IF;
                IF OLD."RestablecidaEnUtc" IS NOT NULL THEN
                    RAISE EXCEPTION 'La revocación de lectura % está restablecida: la fila ya no cambia.', OLD."Id"
                        USING ERRCODE = 'check_violation';
                END IF;
                IF NEW."Id" IS DISTINCT FROM OLD."Id"
                   OR NEW."TenantId" IS DISTINCT FROM OLD."TenantId"
                   OR NEW."TenantTceId" IS DISTINCT FROM OLD."TenantTceId"
                   OR NEW."RevocadaPorUsuarioId" IS DISTINCT FROM OLD."RevocadaPorUsuarioId"
                   OR NEW."RevocadaEnUtc" IS DISTINCT FROM OLD."RevocadaEnUtc"
                THEN
                    RAISE EXCEPTION 'La revocación de lectura % no cambia lo que revocó: se restablece y se revoca otra vez.', OLD."Id"
                        USING ERRCODE = 'check_violation';
                END IF;
                RETURN NEW;
            END;
            $$;

            CREATE FUNCTION public.confirmacion_tenant_tce_inmutable() RETURNS trigger
                LANGUAGE plpgsql
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
            BEGIN
                IF TG_OP = 'INSERT' THEN
                    IF NEW."SustituidaEnUtc" IS NOT NULL OR NEW."SustituidaPorUsuarioId" IS NOT NULL THEN
                        RAISE EXCEPTION 'La decisión % sobre el Tenant TCE nace vigente: la sustitución es su transición, no un dato del alta.', NEW."Id"
                            USING ERRCODE = 'check_violation';
                    END IF;
                    RETURN NEW;
                END IF;
                IF OLD."SustituidaEnUtc" IS NOT NULL THEN
                    RAISE EXCEPTION 'La decisión % sobre el Tenant TCE está sustituida: la fila ya no cambia.', OLD."Id"
                        USING ERRCODE = 'check_violation';
                END IF;
                IF NEW."Id" IS DISTINCT FROM OLD."Id"
                   OR NEW."TenantId" IS DISTINCT FROM OLD."TenantId"
                   OR NEW."TenantTceId" IS DISTINCT FROM OLD."TenantTceId"
                   OR NEW."Estado" IS DISTINCT FROM OLD."Estado"
                   OR NEW."DecididaPorUsuarioId" IS DISTINCT FROM OLD."DecididaPorUsuarioId"
                   OR NEW."DecididaEnUtc" IS DISTINCT FROM OLD."DecididaEnUtc"
                THEN
                    RAISE EXCEPTION 'La decisión % sobre el Tenant TCE no cambia: se sustituye por otra fila.', OLD."Id"
                        USING ERRCODE = 'check_violation';
                END IF;
                RETURN NEW;
            END;
            $$;

            CREATE TRIGGER "TR_ConsentimientosLectura_Inmutable" BEFORE INSERT OR UPDATE ON public."ConsentimientosLecturaDocumental" FOR EACH ROW EXECUTE FUNCTION public.consentimiento_lectura_inmutable();
            CREATE TRIGGER "TR_RevocacionesLecturaTce_Inmutable" BEFORE INSERT OR UPDATE ON public."RevocacionesLecturaTenantTce" FOR EACH ROW EXECUTE FUNCTION public.revocacion_lectura_tce_inmutable();
            CREATE TRIGGER "TR_ConfirmacionesTenantTce_Inmutable" BEFORE INSERT OR UPDATE ON public."ConfirmacionesTenantTce" FOR EACH ROW EXECUTE FUNCTION public.confirmacion_tenant_tce_inmutable();

            CREATE FUNCTION public.app_inbound_tce_tenants_tec_con_lectura()
                RETURNS TABLE("TenantTecId" uuid)
                LANGUAGE plpgsql VOLATILE SECURITY DEFINER
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
            #variable_conflict use_column
            DECLARE
                v_tce uuid;
                v_hoy date;
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles
                                WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                    RAISE EXCEPTION 'El rol % no evita la RLS: la lectura Inbound no puede comprobar los datos del Tenant propietario', current_user;
                END IF;
                IF NOT COALESCE(public.app_ctx_valido(), false) OR public.app_ctx_tenant_id() IS NULL OR public.app_ctx_usuario_id() IS NULL THEN
                    RAISE EXCEPTION 'Sin contexto firmado con Tenant y usuario: no se lee nada de otro Tenant.' USING ERRCODE = '42501';
                END IF;
                v_tce := public.app_ctx_tenant_id();
                v_hoy := (pg_catalog.now() AT TIME ZONE 'Europe/Madrid')::date;
                RETURN QUERY
                    SELECT DISTINCT c."TenantContratistaId"
                      FROM public."ContratosAcceso" c
                     WHERE c."TenantId" = v_tce
                       AND NOT c."EstaEliminado"
                       AND c."Estado" IN ('Activo', 'Finalizado')
                       AND c."FechaInicio" <= v_hoy
                       AND (c."FechaFin" IS NULL OR v_hoy <= c."FechaFin")
                       AND (c."FechaCierreReal" IS NULL OR v_hoy <= c."FechaCierreReal")
                       AND c."TenantContratistaId" IS NOT NULL
                       AND EXISTS (SELECT 1 FROM public."ProductosContratados" pc
                                    WHERE pc."TenantId" = v_tce AND pc."Linea" = 'Inbound'
                                      AND pc."Estado" = 'Vigente' AND NOT pc."EstaEliminado"
                                      AND pc."VigenteDesdeUtc" <= pg_catalog.clock_timestamp())
                       AND EXISTS (SELECT 1 FROM public."ConsentimientosLecturaDocumental" co
                                    WHERE co."TenantId" = c."TenantContratistaId" AND co."RevocadoEnUtc" IS NULL)
                       AND EXISTS (SELECT 1 FROM public."ConfirmacionesTenantTce" cf
                                    WHERE cf."TenantId" = c."TenantContratistaId" AND cf."TenantTceId" = v_tce
                                      AND cf."Estado" = 'Confirmado' AND cf."SustituidaEnUtc" IS NULL)
                       AND NOT EXISTS (SELECT 1 FROM public."RevocacionesLecturaTenantTce" r
                                        WHERE r."TenantId" = c."TenantContratistaId" AND r."TenantTceId" = v_tce
                                          AND r."RestablecidaEnUtc" IS NULL)
                     ORDER BY 1;
            END;
            $$;
            REVOKE ALL ON FUNCTION public.app_inbound_tce_tenants_tec_con_lectura() FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;
            GRANT EXECUTE ON FUNCTION public.app_inbound_tce_tenants_tec_con_lectura() TO cae_app_runtime;
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ConfirmacionesTenantTce",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantTceId = table.Column<Guid>(type: "uuid", nullable: false),
                    Estado = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    DecididaPorUsuarioId = table.Column<Guid>(type: "uuid", nullable: false),
                    DecididaEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    SustituidaPorUsuarioId = table.Column<Guid>(type: "uuid", nullable: true),
                    SustituidaEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ConfirmacionesTenantTce", x => x.Id);
                    table.CheckConstraint("CK_ConfirmacionesTenantTce_Estado", "\"Estado\" IN ('Confirmado', 'Rechazado')");
                    table.CheckConstraint("CK_ConfirmacionesTenantTce_SustitucionEntera", "(\"SustituidaEnUtc\" IS NULL) = (\"SustituidaPorUsuarioId\" IS NULL)");
                    table.CheckConstraint("CK_ConfirmacionesTenantTce_SustitucionNoAnterior", "\"SustituidaEnUtc\" IS NULL OR \"SustituidaEnUtc\" >= \"DecididaEnUtc\"");
                    table.CheckConstraint("CK_ConfirmacionesTenantTce_TceAjeno", "\"TenantTceId\" <> \"TenantId\"");
                });

            migrationBuilder.CreateTable(
                name: "ConsentimientosLecturaDocumental",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OtorgadoPorUsuarioId = table.Column<Guid>(type: "uuid", nullable: false),
                    OtorgadoEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    VersionTexto = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    RevocadoPorUsuarioId = table.Column<Guid>(type: "uuid", nullable: true),
                    RevocadoEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ConsentimientosLecturaDocumental", x => x.Id);
                    table.CheckConstraint("CK_ConsentimientosLectura_RevocacionEntera", "(\"RevocadoEnUtc\" IS NULL) = (\"RevocadoPorUsuarioId\" IS NULL)");
                    table.CheckConstraint("CK_ConsentimientosLectura_RevocacionNoAnterior", "\"RevocadoEnUtc\" IS NULL OR \"RevocadoEnUtc\" >= \"OtorgadoEnUtc\"");
                    table.CheckConstraint("CK_ConsentimientosLectura_VersionTextoNoVacia", "btrim(\"VersionTexto\") <> ''");
                });

            migrationBuilder.CreateTable(
                name: "RevocacionesLecturaTenantTce",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantTceId = table.Column<Guid>(type: "uuid", nullable: false),
                    RevocadaPorUsuarioId = table.Column<Guid>(type: "uuid", nullable: false),
                    RevocadaEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    RestablecidaPorUsuarioId = table.Column<Guid>(type: "uuid", nullable: true),
                    RestablecidaEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RevocacionesLecturaTenantTce", x => x.Id);
                    table.CheckConstraint("CK_RevocacionesLecturaTce_RestablecimientoEntero", "(\"RestablecidaEnUtc\" IS NULL) = (\"RestablecidaPorUsuarioId\" IS NULL)");
                    table.CheckConstraint("CK_RevocacionesLecturaTce_RestablecimientoNoAnterior", "\"RestablecidaEnUtc\" IS NULL OR \"RestablecidaEnUtc\" >= \"RevocadaEnUtc\"");
                    table.CheckConstraint("CK_RevocacionesLecturaTce_TceAjeno", "\"TenantTceId\" <> \"TenantId\"");
                });

            migrationBuilder.CreateIndex(
                name: "IX_ConfirmacionesTenantTce_UnaVigentePorPar",
                table: "ConfirmacionesTenantTce",
                columns: new[] { "TenantId", "TenantTceId" },
                unique: true,
                filter: "\"SustituidaEnUtc\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_ConsentimientosLectura_UnoSinRevocarPorTenant",
                table: "ConsentimientosLecturaDocumental",
                column: "TenantId",
                unique: true,
                filter: "\"RevocadoEnUtc\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_RevocacionesLecturaTce_UnaVigentePorPar",
                table: "RevocacionesLecturaTenantTce",
                columns: new[] { "TenantId", "TenantTceId" },
                unique: true,
                filter: "\"RestablecidaEnUtc\" IS NULL");

            // Tablas del Tenant TEC con RLS estándar por contexto firmado (patrón de PlantillasCredencial); una sola política,
            // así que el Tenant TCE nunca ve la fila. Runtime: SELECT, INSERT y UPDATE solo de las columnas de la única
            // transición; sin DELETE. Sin IVersionable: el disparador rechaza la segunda transición. Soporte TALVEG: solo
            // SELECT (patrón de ContratosAcceso), dentro del Tenant de su contexto, que solo abre una Sesión Privilegiada.
            // Aprovisionamiento: nada. Disparadores sin SECURITY DEFINER, para cualquier rol (BEFORE INSERT OR UPDATE, patrón
            // de DelegacionesTenant): una fila nace sin su transición hecha, una fila revocada, restablecida o sustituida no
            // cambia, y las columnas de nacimiento nunca.
            //
            // app_inbound_tce_tenants_tec_con_lectura(): contrato de app_inbound_tec_credenciales() (SECURITY DEFINER,
            // search_path fijo, falla cerrada sin propietario que evite la RLS, 42501 sin contexto firmado). Sin parámetros:
            // el Tenant TCE sale de app_ctx_tenant_id(). Devuelve los Tenants TEC con un contrato de acceso vinculado que pasa
            // el gate D10 con el mismo predicado de contrato que app_inbound_tenant_contratista_del_contrato() tal como la
            // deja GateInboundConRelojDeEvaluacion (no eliminado, Activo o Finalizado, en fechas, sin cierre real o con uno de
            // hoy o futuro, vinculado y con línea Inbound vigente del Tenant TCE), con el reloj v_hoy de Europe/Madrid: un
            // Pendiente de confirmar, un Suspendido, un Cancelado, un Rechazado o un cierre real de ayer no cuentan, sea cual
            // sea su estado. Además: consentimiento sin revocar,
            // confirmación vigente en estado Confirmado del Tenant TEC hacia él y sin revocación vigente para él; nada de quién,
            // cuándo ni qué texto. El contrato lo escribe el Tenant TCE (puede nacer Activo); la confirmación vive en el Tenant
            // TEC (P-1), así que el Tenant TCE no puede fabricar su propia lectura. VOLATILE por clock_timestamp(). Los
            // Trabajadores asignados los comprueban los lectores de B-09b. EXECUTE solo para el runtime; nada la llama aún.
            migrationBuilder.Sql(Seguridad);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP FUNCTION IF EXISTS public.app_inbound_tce_tenants_tec_con_lectura();");

            migrationBuilder.DropTable(
                name: "ConfirmacionesTenantTce");

            migrationBuilder.DropTable(
                name: "ConsentimientosLecturaDocumental");

            migrationBuilder.DropTable(
                name: "RevocacionesLecturaTenantTce");

            // Los disparadores caen con sus tablas; sus funciones, no.
            migrationBuilder.Sql(
                """
                DROP FUNCTION public.confirmacion_tenant_tce_inmutable();
                DROP FUNCTION public.revocacion_lectura_tce_inmutable();
                DROP FUNCTION public.consentimiento_lectura_inmutable();
                """);
        }
    }
}
