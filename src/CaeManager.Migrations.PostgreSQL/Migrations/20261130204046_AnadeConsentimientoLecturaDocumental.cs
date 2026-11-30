using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>
    /// B-09a (CA-22, D-5): esquema del consentimiento único de lectura documental del Tenant TEC
    /// (<c>ConsentimientosLecturaDocumental</c>), de su revocación por Tenant TCE (<c>RevocacionesLecturaTenantTce</c>) y de la
    /// función con la que el Tenant TCE sabe qué Tenants TEC le dejan leer. Solo añade: no toca
    /// <c>AutorizacionesLecturaDocumental</c> ni ninguna función de lectura existente, que retira o reescribe una PR posterior.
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

            CREATE FUNCTION public.consentimiento_lectura_inmutable() RETURNS trigger
                LANGUAGE plpgsql
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
            BEGIN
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

            CREATE TRIGGER "TR_ConsentimientosLectura_Inmutable" BEFORE UPDATE ON public."ConsentimientosLecturaDocumental" FOR EACH ROW EXECUTE FUNCTION public.consentimiento_lectura_inmutable();
            CREATE TRIGGER "TR_RevocacionesLecturaTce_Inmutable" BEFORE UPDATE ON public."RevocacionesLecturaTenantTce" FOR EACH ROW EXECUTE FUNCTION public.revocacion_lectura_tce_inmutable();

            CREATE FUNCTION public.app_inbound_tce_tenants_tec_con_lectura()
                RETURNS TABLE("TenantTecId" uuid)
                LANGUAGE plpgsql STABLE SECURITY DEFINER
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
            #variable_conflict use_column
            DECLARE
                v_tce uuid;
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles
                                WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                    RAISE EXCEPTION 'El rol % no evita la RLS: la lectura Inbound no puede comprobar los datos del Tenant propietario', current_user;
                END IF;
                IF NOT COALESCE(public.app_ctx_valido(), false) OR public.app_ctx_tenant_id() IS NULL OR public.app_ctx_usuario_id() IS NULL THEN
                    RAISE EXCEPTION 'Sin contexto firmado con Tenant y usuario: no se lee nada de otro Tenant.' USING ERRCODE = '42501';
                END IF;
                v_tce := public.app_ctx_tenant_id();
                RETURN QUERY
                    SELECT DISTINCT c."TenantContratistaId"
                      FROM public."ContratosAcceso" c
                     WHERE c."TenantId" = v_tce
                       AND c."TenantContratistaId" IS NOT NULL
                       AND NOT c."EstaEliminado"
                       AND EXISTS (SELECT 1 FROM public."ConsentimientosLecturaDocumental" co
                                    WHERE co."TenantId" = c."TenantContratistaId" AND co."RevocadoEnUtc" IS NULL)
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

            // Las dos tablas son del Tenant TEC (Tenant propietario): RLS estándar por TenantId con el contexto firmado, como
            // PlantillasCredencial y RegistrosAcceso. Una sola política por tabla: ninguna deja ver la fila al Tenant TCE, que
            // solo sabe si lee por app_inbound_tce_tenants_tec_con_lectura().
            //
            // Privilegios (todo se revoca primero, también a PUBLIC):
            //   cae_app_runtime: SELECT e INSERT, y UPDATE solo de las dos columnas de la única transición (revocar el
            //     consentimiento; restablecer la revocación). Sin DELETE: se revoca o se restablece, no se borra. Las
            //     entidades no son IVersionable: la transición es única y el disparador rechaza la segunda, así que dos
            //     escrituras simultáneas no pasan las dos.
            //   cae_app_soporte: solo SELECT, como ContratosAcceso y AutorizacionesLecturaDocumental. Bajo aislamiento_tenant
            //     solo ve filas del Tenant de su contexto firmado, que únicamente abre una Sesión Privilegiada.
            //   cae_app_aprovisionamiento: nada. La retirada de un Tenant de demo borra con la identidad de bootstrap.
            //
            // Disparadores (plpgsql, sin SECURITY DEFINER, search_path fijo; valen para cualquier rol, también para el
            // propietario): una fila ya revocada o restablecida no cambia en nada, y las columnas de nacimiento nunca cambian.
            //
            // app_inbound_tce_tenants_tec_con_lectura(): mismo contrato que app_inbound_tec_credenciales(). plpgsql SECURITY
            // DEFINER con el propietario de las migraciones, search_path fijo y nombres cualificados; si su propietario no
            // evita la RLS, falla cerrada; sin contexto firmado con Tenant y usuario lanza 42501. Sin parámetros: el Tenant
            // TCE sale de app_ctx_tenant_id(), nunca de un argumento ni del GUC suelto. Devuelve solo los Tenants TEC que
            // (1) tienen un contrato de acceso vinculado y no eliminado en el Tenant TCE, (2) un consentimiento sin revocar y
            // (3) ninguna revocación vigente para ese Tenant TCE. No dice quién consintió, cuándo ni con qué texto, y no
            // enseña nada de un Tenant TEC sin contrato con quien pregunta. No es la lectura: el estado y la vigencia del
            // contrato, la línea Inbound y los Trabajadores asignados los comprueban los lectores de B-09b. STABLE: no lee
            // el reloj. EXECUTE solo para cae_app_runtime. Nada la llama todavía: compatible con la ranura anterior.
            migrationBuilder.Sql(Seguridad);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP FUNCTION IF EXISTS public.app_inbound_tce_tenants_tec_con_lectura();");

            migrationBuilder.DropTable(
                name: "ConsentimientosLecturaDocumental");

            migrationBuilder.DropTable(
                name: "RevocacionesLecturaTenantTce");

            // Los disparadores caen con sus tablas; sus funciones, no.
            migrationBuilder.Sql(
                """
                DROP FUNCTION public.revocacion_lectura_tce_inmutable();
                DROP FUNCTION public.consentimiento_lectura_inmutable();
                """);
        }
    }
}
