using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>
    /// B-21a (X-3 y B-12 del plan de Inbound; IN-D7, Chris 2026-12-02): esquema aditivo de las señales sin datos del Tenant TEC
    /// al Tenant TCE. Sin lógica de Application: el procesador que consume las señales es B-12b, y el índice de documentos por
    /// validar (B-21, D-4) va en una PR posterior.
    /// <para>
    /// <c>SenalesInbound</c> vive en el Tenant TCE y lleva solo ids y el tipo. La escribe <c>app_inbound_senalar(tipo, id)</c>,
    /// que llama el Tenant TEC (sale del contexto firmado) y que calcula ella misma a qué Tenants TCE y por qué contratos avisa
    /// con la condición de X-1 de B-09a2: <c>app_inbound_lectura_del_contrato</c> (gate D10 con la línea Inbound, C1, C2 y C3) y
    /// <c>app_inbound_documentos_del_contrato</c> (filtros del Documento y C4). No las duplica: las llama. El runtime del Tenant
    /// TCE lee la señal y la marca procesada; no la inserta ni la borra.
    /// </para>
    /// </summary>
    public partial class AnadeSenalesInbound : Migration
    {        // RLS, privilegios y disparador de SenalesInbound. Una sola política: el Tenant TEC que avisa no ve la señal. Runtime:
        // SELECT y UPDATE solo de ProcesadaEnUtc; sin INSERT (solo app_inbound_senalar, que corre como el propietario) ni
        // DELETE. Soporte TALVEG: SELECT, dentro del Tenant de su contexto. Aprovisionamiento: nada. El disparador, sin
        // SECURITY DEFINER y para cualquier rol: la señal nace sin procesar, solo cambia ProcesadaEnUtc y una vez.
        public static readonly string TablaSenales =
            """
            ALTER TABLE public."SenalesInbound" ENABLE ROW LEVEL SECURITY;
            ALTER TABLE ONLY public."SenalesInbound" FORCE ROW LEVEL SECURITY;
            CREATE POLICY aislamiento_tenant ON public."SenalesInbound"
                USING ("TenantId" = (SELECT public.app_ctx_tenant_id()))
                WITH CHECK ("TenantId" = (SELECT public.app_ctx_tenant_id()));
            REVOKE ALL ON TABLE public."SenalesInbound" FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
            GRANT SELECT ON TABLE public."SenalesInbound" TO cae_app_runtime;
            GRANT UPDATE ("ProcesadaEnUtc") ON TABLE public."SenalesInbound" TO cae_app_runtime;
            GRANT SELECT ON TABLE public."SenalesInbound" TO cae_app_soporte;

            CREATE FUNCTION public.senal_inbound_solo_se_procesa() RETURNS trigger
                LANGUAGE plpgsql
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
            BEGIN
                IF TG_OP = 'INSERT' THEN
                    IF NEW."ProcesadaEnUtc" IS NOT NULL THEN
                        RAISE EXCEPTION 'La señal % nace sin procesar.', NEW."Id"
                            USING ERRCODE = 'check_violation';
                    END IF;
                    RETURN NEW;
                END IF;
                IF OLD."ProcesadaEnUtc" IS NOT NULL THEN
                    RAISE EXCEPTION 'La señal % ya está procesada: la fila ya no cambia.', OLD."Id"
                        USING ERRCODE = 'check_violation';
                END IF;
                IF NEW."Id" IS DISTINCT FROM OLD."Id"
                   OR NEW."TenantId" IS DISTINCT FROM OLD."TenantId"
                   OR NEW."TenantOrigenId" IS DISTINCT FROM OLD."TenantOrigenId"
                   OR NEW."ContratoAccesoId" IS DISTINCT FROM OLD."ContratoAccesoId"
                   OR NEW."Tipo" IS DISTINCT FROM OLD."Tipo"
                   OR NEW."ObjetoId" IS DISTINCT FROM OLD."ObjetoId"
                   OR NEW."CreadaEnUtc" IS DISTINCT FROM OLD."CreadaEnUtc"
                THEN
                    RAISE EXCEPTION 'La señal % solo cambia al procesarse.', OLD."Id"
                        USING ERRCODE = 'check_violation';
                END IF;
                RETURN NEW;
            END;
            $$;
            CREATE TRIGGER "TR_SenalesInbound_SoloSeProcesa" BEFORE INSERT OR UPDATE ON public."SenalesInbound" FOR EACH ROW EXECUTE FUNCTION public.senal_inbound_solo_se_procesa();
            """.ReplaceLineEndings("\n");

        // app_inbound_senalar(p_tipo, p_id): contrato de app_inbound_tec_contratos_vinculados (SECURITY DEFINER, search_path
        // fijo, falla cerrada sin propietario que evite la RLS, 42501 sin contexto firmado con Tenant y usuario, EXECUTE solo
        // para el runtime). El Tenant TEC sale de app_ctx_tenant_id(), nunca de un parámetro, y los Tenants TCE y sus
        // contratos los calcula la función: los contratos no eliminados de cualquier Tenant TCE vinculados al Tenant TEC del
        // contexto por los que app_inbound_lectura_del_contrato da lectura hoy (gate D10, línea Inbound, C1, C2 y C3) y por
        // los que app_inbound_documentos_del_contrato devuelve el objeto (filtros del Documento y C4). Es exactamente la
        // condición de las tres funciones de lectura de X-1; si cambia allí, cambia aquí. Un id que no es un Documento del
        // Tenant TEC del contexto, o que su Tenant TCE no puede leer, no deja ninguna señal. Idempotente: con una señal sin
        // procesar del mismo contrato, tipo y objeto, no hace nada. No devuelve nada: el Tenant TEC no aprende de aquí a quién
        // avisó. Un tipo distinto de DocumentoSubido o un id nulo son un error del llamante (22023), no una señal vacía.
        public static readonly string FuncionSenalar =
            """
            CREATE FUNCTION public.app_inbound_senalar(p_tipo text, p_id uuid)
                RETURNS void
                LANGUAGE plpgsql VOLATILE SECURITY DEFINER
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
            DECLARE
                v_tec uuid;
                v_hoy date;
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles
                                WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                    RAISE EXCEPTION 'El rol % no evita la RLS: la señal Inbound no puede comprobar los datos del Tenant propietario', current_user;
                END IF;
                IF NOT COALESCE(public.app_ctx_valido(), false) OR public.app_ctx_tenant_id() IS NULL OR public.app_ctx_usuario_id() IS NULL THEN
                    RAISE EXCEPTION 'Sin contexto firmado con Tenant y usuario: no se avisa a otro Tenant.' USING ERRCODE = '42501';
                END IF;
                IF p_tipo IS DISTINCT FROM 'DocumentoSubido' OR p_id IS NULL THEN
                    RAISE EXCEPTION 'Señal Inbound no admitida: tipo %, id %.', p_tipo, p_id USING ERRCODE = '22023';
                END IF;
                v_tec := public.app_ctx_tenant_id();
                v_hoy := (pg_catalog.now() AT TIME ZONE 'Europe/Madrid')::date;
                INSERT INTO public."SenalesInbound" ("Id", "TenantId", "TenantOrigenId", "ContratoAccesoId", "Tipo", "ObjetoId", "CreadaEnUtc")
                SELECT public.app_inbound_nuevo_id(), c."TenantId", v_tec, c."Id", p_tipo, p_id, pg_catalog.now()
                  FROM public."ContratosAcceso" c
                  CROSS JOIN LATERAL public.app_inbound_lectura_del_contrato(c."TenantId", c."Id", v_hoy) l
                 WHERE c."TenantContratistaId" = v_tec
                   AND c."TenantId" <> v_tec
                   AND l.tenant_contratista = v_tec
                   AND EXISTS (SELECT 1 FROM public.app_inbound_documentos_del_contrato(v_tec, c."TenantId", c."Id", l.centro_id) x
                                WHERE x = p_id)
                ON CONFLICT ("TenantId", "ContratoAccesoId", "Tipo", "ObjetoId") WHERE "ProcesadaEnUtc" IS NULL DO NOTHING;
            END;
            $$;
            REVOKE ALL ON FUNCTION public.app_inbound_senalar(text, uuid) FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;
            GRANT EXECUTE ON FUNCTION public.app_inbound_senalar(text, uuid) TO cae_app_runtime;
            """.ReplaceLineEndings("\n");

        // El Down no borra señales: si hay alguna, se niega (precedente: AnadeAsignacionYCorteLecturaInbound). Revertir con
        // señales sin procesar perdería avisos que el procesador B-12b aún no ha leído.
        // La comprobación tiene que ver las señales de todos los Tenants. Con FORCE, ni el propietario evita la RLS: sin Tenant
        // en el contexto no vería ninguna y el Down las borraría. Por eso quita FORCE antes de contar: solo puede el
        // propietario de la tabla (o un miembro con INHERIT del rol propietario), y cualquier otro rol falla aquí, cerrado,
        // como fallaría después en el DROP TABLE. La negativa por row_security_active es redundante con el código de hoy
        // (quien pasa el ALTER ya no está sujeto a la RLS de la tabla) y queda como defensa: si un cambio futuro la dejara
        // activa, se niega en vez de contar cero. La guarda exige correr dentro de la transacción de la migración (no con
        // un guion generado con --no-transactions): si aborta, el ALTER se deshace y la tabla queda con FORCE; si no
        // aborta, la tabla se borra a continuación.
        public static readonly string NegarDownConDatos =
            """
            LOCK TABLE public."SenalesInbound" IN ACCESS EXCLUSIVE MODE;
            ALTER TABLE ONLY public."SenalesInbound" NO FORCE ROW LEVEL SECURITY;
            DO $migracion$
            BEGIN
                IF pg_catalog.row_security_active('public."SenalesInbound"'::regclass) THEN
                    RAISE EXCEPTION 'AnadeSenalesInbound no se revierte: el rol % sigue sujeto a la RLS de SenalesInbound y no vería las señales de todos los Tenants.', current_user
                        USING ERRCODE = '42501';
                END IF;
                IF EXISTS (SELECT 1 FROM public."SenalesInbound") THEN
                    RAISE EXCEPTION 'AnadeSenalesInbound no se revierte: hay señales de Tenants TCE con origen en un Tenant TEC, y revertir las borraría.';
                END IF;
            END
            $migracion$;
            """.ReplaceLineEndings("\n");

        public static readonly string QuitaFuncionYDisparador =
            """
            DROP FUNCTION public.app_inbound_senalar(text, uuid);
            DROP TRIGGER "TR_SenalesInbound_SoloSeProcesa" ON public."SenalesInbound";
            DROP FUNCTION public.senal_inbound_solo_se_procesa();
            """.ReplaceLineEndings("\n");

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "SenalesInbound",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantOrigenId = table.Column<Guid>(type: "uuid", nullable: false),
                    ContratoAccesoId = table.Column<Guid>(type: "uuid", nullable: false),
                    Tipo = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    ObjetoId = table.Column<Guid>(type: "uuid", nullable: false),
                    CreadaEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ProcesadaEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SenalesInbound", x => x.Id);
                    table.CheckConstraint("CK_SenalesInbound_OrigenEnOtroTenant", "\"TenantOrigenId\" <> \"TenantId\"");
                    table.CheckConstraint("CK_SenalesInbound_ProcesadaNoAnterior", "\"ProcesadaEnUtc\" IS NULL OR \"ProcesadaEnUtc\" >= \"CreadaEnUtc\"");
                    table.CheckConstraint("CK_SenalesInbound_Tipo", "\"Tipo\" IN ('DocumentoSubido')");
                    table.ForeignKey(
                        name: "FK_SenalesInbound_ContratosAcceso_TenantId_ContratoAccesoId",
                        columns: x => new { x.TenantId, x.ContratoAccesoId },
                        principalTable: "ContratosAcceso",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SenalesInbound_SinProcesar",
                table: "SenalesInbound",
                columns: new[] { "TenantId", "CreadaEnUtc" },
                filter: "\"ProcesadaEnUtc\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_SenalesInbound_UnaSinProcesar",
                table: "SenalesInbound",
                columns: new[] { "TenantId", "ContratoAccesoId", "Tipo", "ObjetoId" },
                unique: true,
                filter: "\"ProcesadaEnUtc\" IS NULL");

            migrationBuilder.Sql(TablaSenales);
            migrationBuilder.Sql(FuncionSenalar);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(NegarDownConDatos);
            migrationBuilder.Sql(QuitaFuncionYDisparador);

            migrationBuilder.DropTable(
                name: "SenalesInbound");
        }
    }
}
