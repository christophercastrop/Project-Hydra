using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>
    /// B-21a (X-3, B-12 y B-21; D-3 y D-4 del plan de Inbound; IN-D7, Chris 2026-12-02): esquema aditivo de las señales sin
    /// datos del Tenant TEC al Tenant TCE y del índice de documentos por validar del Tenant TCE. Sin lógica de Application: el
    /// procesador que consume las señales y escribe el índice es B-12b, y la Query de «Documentación pendiente» y el filtro del
    /// selector de reclamación vienen después.
    /// <para>
    /// <b>Señal.</b> <c>SenalesInbound</c> vive en el Tenant TCE y lleva solo ids y el tipo. La escribe
    /// <c>app_inbound_senalar(tipo, id)</c>, que llama el Tenant TEC (sale del contexto firmado) y que calcula ella misma a qué
    /// Tenants TCE y por qué contratos avisa con la condición de X-1 de B-09a2: <c>app_inbound_lectura_del_contrato</c> (gate
    /// D10 con la línea Inbound, C1, C2 y C3) y <c>app_inbound_documentos_del_contrato</c> (filtros del Documento y C4). No las
    /// duplica: las llama. El runtime del Tenant TCE lee la señal y la marca procesada; no la inserta ni la borra.
    /// </para>
    /// <para>
    /// <b>Índice.</b> <c>PendientesValidacionInbound</c> vive en el Tenant TCE y guarda solo metadatos (D-4): ids, fechas del
    /// Documento y estado, sin archivo ni datos del sujeto. Solo avanza (pendiente, con veredicto o retirada) y no se borra.
    /// </para>
    /// </summary>
    public partial class AnadeSenalesEIndicePendientesInbound : Migration
    {
        // RLS, privilegios y disparador de SenalesInbound. Una sola política: el Tenant TEC que avisa no ve la señal. Runtime:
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

        // RLS, privilegios y disparador de PendientesValidacionInbound. Una sola política: el Tenant TEC no ve el índice.
        // Runtime: SELECT, INSERT y UPDATE solo de Estado y ResueltoEnUtc; sin DELETE. Soporte TALVEG: SELECT. Aprovisionamiento:
        // nada. El disparador, sin SECURITY DEFINER y para cualquier rol: la entrada nace pendiente, sale una sola vez (con
        // veredicto o retirada), su procedencia no cambia y, una vez fuera, la fila ya no cambia.
        public static readonly string TablaPendientes =
            """
            ALTER TABLE public."PendientesValidacionInbound" ENABLE ROW LEVEL SECURITY;
            ALTER TABLE ONLY public."PendientesValidacionInbound" FORCE ROW LEVEL SECURITY;
            CREATE POLICY aislamiento_tenant ON public."PendientesValidacionInbound"
                USING ("TenantId" = (SELECT public.app_ctx_tenant_id()))
                WITH CHECK ("TenantId" = (SELECT public.app_ctx_tenant_id()));
            REVOKE ALL ON TABLE public."PendientesValidacionInbound" FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
            GRANT SELECT, INSERT ON TABLE public."PendientesValidacionInbound" TO cae_app_runtime;
            GRANT UPDATE ("Estado", "ResueltoEnUtc") ON TABLE public."PendientesValidacionInbound" TO cae_app_runtime;
            GRANT SELECT ON TABLE public."PendientesValidacionInbound" TO cae_app_soporte;

            CREATE FUNCTION public.pendiente_validacion_inbound_solo_avanza() RETURNS trigger
                LANGUAGE plpgsql
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
            BEGIN
                IF TG_OP = 'INSERT' THEN
                    IF NEW."Estado" IS DISTINCT FROM 'PendienteDeVeredicto' OR NEW."ResueltoEnUtc" IS NOT NULL THEN
                        RAISE EXCEPTION 'La entrada % nace pendiente de veredicto: salir del índice es su transición.', NEW."Id"
                            USING ERRCODE = 'check_violation';
                    END IF;
                    RETURN NEW;
                END IF;
                IF OLD."Estado" IS DISTINCT FROM 'PendienteDeVeredicto' THEN
                    RAISE EXCEPTION 'La entrada % ya salió del índice: la fila ya no cambia.', OLD."Id"
                        USING ERRCODE = 'check_violation';
                END IF;
                IF NEW."Id" IS DISTINCT FROM OLD."Id"
                   OR NEW."TenantId" IS DISTINCT FROM OLD."TenantId"
                   OR NEW."ContratoAccesoId" IS DISTINCT FROM OLD."ContratoAccesoId"
                   OR NEW."TenantOrigenId" IS DISTINCT FROM OLD."TenantOrigenId"
                   OR NEW."DocumentoOrigenId" IS DISTINCT FROM OLD."DocumentoOrigenId"
                   OR NEW."TrabajadorOrigenId" IS DISTINCT FROM OLD."TrabajadorOrigenId"
                   OR NEW."TipoDocumentoId" IS DISTINCT FROM OLD."TipoDocumentoId"
                   OR NEW."FechaEmision" IS DISTINCT FROM OLD."FechaEmision"
                   OR NEW."FechaVencimiento" IS DISTINCT FROM OLD."FechaVencimiento"
                   OR NEW."IndexadoEnUtc" IS DISTINCT FROM OLD."IndexadoEnUtc"
                THEN
                    RAISE EXCEPTION 'La entrada % no cambia de procedencia: sale del índice y se indexa otra.', OLD."Id"
                        USING ERRCODE = 'check_violation';
                END IF;
                RETURN NEW;
            END;
            $$;
            CREATE TRIGGER "TR_PendientesValidacionInbound_SoloAvanza" BEFORE INSERT OR UPDATE ON public."PendientesValidacionInbound" FOR EACH ROW EXECUTE FUNCTION public.pendiente_validacion_inbound_solo_avanza();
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

        // El Down no borra señales ni entradas del índice: si hay alguna, se niega (precedente: AnadeAsignacionYCorteLecturaInbound).
        // Revertir con entradas pendientes haría que el reclamo diario volviera a pedir lo que ya está subido (IN-D7).
        public static readonly string NegarDownConDatos =
            """
            LOCK TABLE public."SenalesInbound" IN SHARE ROW EXCLUSIVE MODE;
            LOCK TABLE public."PendientesValidacionInbound" IN SHARE ROW EXCLUSIVE MODE;
            DO $migracion$
            BEGIN
                IF EXISTS (SELECT 1 FROM public."SenalesInbound") THEN
                    RAISE EXCEPTION 'AnadeSenalesEIndicePendientesInbound no se revierte: hay señales del Tenant TEC, y revertir las borraría.';
                END IF;
                IF EXISTS (SELECT 1 FROM public."PendientesValidacionInbound") THEN
                    RAISE EXCEPTION 'AnadeSenalesEIndicePendientesInbound no se revierte: hay entradas en el índice de pendientes, y revertir las borraría.';
                END IF;
            END
            $migracion$;
            """.ReplaceLineEndings("\n");

        public static readonly string QuitaFuncionYDisparadores =
            """
            DROP FUNCTION public.app_inbound_senalar(text, uuid);
            DROP TRIGGER "TR_PendientesValidacionInbound_SoloAvanza" ON public."PendientesValidacionInbound";
            DROP FUNCTION public.pendiente_validacion_inbound_solo_avanza();
            DROP TRIGGER "TR_SenalesInbound_SoloSeProcesa" ON public."SenalesInbound";
            DROP FUNCTION public.senal_inbound_solo_se_procesa();
            """.ReplaceLineEndings("\n");

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "PendientesValidacionInbound",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ContratoAccesoId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantOrigenId = table.Column<Guid>(type: "uuid", nullable: false),
                    DocumentoOrigenId = table.Column<Guid>(type: "uuid", nullable: false),
                    TrabajadorOrigenId = table.Column<Guid>(type: "uuid", nullable: true),
                    TipoDocumentoId = table.Column<Guid>(type: "uuid", nullable: true),
                    FechaEmision = table.Column<DateOnly>(type: "date", nullable: false),
                    FechaVencimiento = table.Column<DateOnly>(type: "date", nullable: true),
                    IndexadoEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Estado = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    ResueltoEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PendientesValidacionInbound", x => x.Id);
                    table.CheckConstraint("CK_PendientesValidacionInbound_Estado", "\"Estado\" IN ('PendienteDeVeredicto', 'ConVeredicto', 'Retirado')");
                    table.CheckConstraint("CK_PendientesValidacionInbound_OrigenEnOtroTenant", "\"TenantOrigenId\" <> \"TenantId\"");
                    table.CheckConstraint("CK_PendientesValidacionInbound_ResueltoNoAnterior", "\"ResueltoEnUtc\" IS NULL OR \"ResueltoEnUtc\" >= \"IndexadoEnUtc\"");
                    table.CheckConstraint("CK_PendientesValidacionInbound_ResueltoSegunEstado", "(\"Estado\" = 'PendienteDeVeredicto') = (\"ResueltoEnUtc\" IS NULL)");
                    table.CheckConstraint("CK_PendientesValidacionInbound_VencimientoNoAnteriorAEmision", "\"FechaVencimiento\" IS NULL OR \"FechaVencimiento\" >= \"FechaEmision\"");
                    table.ForeignKey(
                        name: "FK_PendientesValidacionInbound_ContratosAcceso_TenantId_Contra~",
                        columns: x => new { x.TenantId, x.ContratoAccesoId },
                        principalTable: "ContratosAcceso",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PendientesValidacionInbound_TiposDocumento_TenantId_TipoDoc~",
                        columns: x => new { x.TenantId, x.TipoDocumentoId },
                        principalTable: "TiposDocumento",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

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
                name: "IX_PendientesValidacionInbound_Cola",
                table: "PendientesValidacionInbound",
                columns: new[] { "TenantId", "IndexadoEnUtc", "Id" },
                filter: "\"Estado\" = 'PendienteDeVeredicto'");

            migrationBuilder.CreateIndex(
                name: "IX_PendientesValidacionInbound_Selector",
                table: "PendientesValidacionInbound",
                columns: new[] { "TenantId", "ContratoAccesoId", "TrabajadorOrigenId", "TipoDocumentoId" },
                filter: "\"Estado\" = 'PendienteDeVeredicto'");

            migrationBuilder.CreateIndex(
                name: "IX_PendientesValidacionInbound_TenantId_TipoDocumentoId",
                table: "PendientesValidacionInbound",
                columns: new[] { "TenantId", "TipoDocumentoId" });

            migrationBuilder.CreateIndex(
                name: "IX_PendientesValidacionInbound_UnaPendiente",
                table: "PendientesValidacionInbound",
                columns: new[] { "TenantId", "ContratoAccesoId", "DocumentoOrigenId" },
                unique: true,
                filter: "\"Estado\" = 'PendienteDeVeredicto'");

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
            migrationBuilder.Sql(TablaPendientes);
            migrationBuilder.Sql(FuncionSenalar);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(NegarDownConDatos);
            migrationBuilder.Sql(QuitaFuncionYDisparadores);

            migrationBuilder.DropTable(
                name: "PendientesValidacionInbound");

            migrationBuilder.DropTable(
                name: "SenalesInbound");
        }
    }
}
