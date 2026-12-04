using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>
    /// B-21b (B-21 del plan de Inbound; IN-D7, Chris 2026-12-02, y D-4, 2026-11-14): índice de documentos por validar del
    /// Tenant TCE, <c>PendientesValidacionInbound</c>. Solo esquema: lo escribirá el procesador de señales (B-12b) y lo leerán
    /// el selector de reclamación (IN-D7) y la cola de Documentación pendiente; nada de eso existe todavía.
    /// <para>
    /// <b>Solo metadatos (D-4).</b> Ids (contrato de acceso y tipo de documento de este Tenant; Documento y Trabajador de
    /// origen en el Tenant TEC del contrato, sin FK), el instante de entrada y salida y el estado. El Tenant TEC y la Empresa
    /// contratista salen del contrato y no se copian. Ni archivo, ni fechas del Documento, ni nombre, ni texto libre: lo que la
    /// pantalla enseñe se lee por X-1, con su traza. Antes de escribir datos reales hace falta la consulta al DPD de D-4
    /// (DN-12 a), que también debe fijar la retención de las entradas resueltas.
    /// </para>
    /// </summary>
    public partial class AnadeIndicePendientesValidacionInbound : Migration
    {
        // RLS, privilegios y disparador de PendientesValidacionInbound. Una sola política: el Tenant TEC no ve el índice.
        // Runtime: SELECT, INSERT (el procesador del Tenant TCE indexa bajo el runtime; INSERT ... ON CONFLICT DO NOTHING solo
        // necesita INSERT) y UPDATE solo de Estado, ResueltoEnUtc y TipoDocumentoId (la correspondencia de tipos puede llegar
        // o corregirse mientras la entrada está pendiente); sin DELETE. Soporte TALVEG: SELECT, dentro del Tenant de su
        // contexto. Aprovisionamiento: nada. El disparador, sin SECURITY DEFINER y para cualquier rol: la entrada nace
        // pendiente, sale una sola vez (con veredicto o retirada), su procedencia no cambia y, una vez fuera, la fila ya no
        // cambia (tampoco el tipo). Toda columna nueva de la entidad que no sea la salida ni el tipo debe entrar en su
        // comparación (PendientesValidacionInboundEsquemaTests lo comprueba contra el modelo de EF).
        public static readonly string TablaPendientes =
            """
            ALTER TABLE public."PendientesValidacionInbound" ENABLE ROW LEVEL SECURITY;
            ALTER TABLE ONLY public."PendientesValidacionInbound" FORCE ROW LEVEL SECURITY;
            CREATE POLICY aislamiento_tenant ON public."PendientesValidacionInbound"
                USING ("TenantId" = (SELECT public.app_ctx_tenant_id()))
                WITH CHECK ("TenantId" = (SELECT public.app_ctx_tenant_id()));
            REVOKE ALL ON TABLE public."PendientesValidacionInbound" FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
            GRANT SELECT, INSERT ON TABLE public."PendientesValidacionInbound" TO cae_app_runtime;
            GRANT UPDATE ("Estado", "ResueltoEnUtc", "TipoDocumentoId") ON TABLE public."PendientesValidacionInbound" TO cae_app_runtime;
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
                   OR NEW."DocumentoOrigenId" IS DISTINCT FROM OLD."DocumentoOrigenId"
                   OR NEW."TrabajadorOrigenId" IS DISTINCT FROM OLD."TrabajadorOrigenId"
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

        // El Down no borra entradas del índice: si hay alguna, se niega (precedente: AnadeSenalesInbound). Revertir con
        // entradas pendientes haría que el reclamo volviera a pedir lo que ya está subido (IN-D7).
        // La comprobación tiene que ver las entradas de todos los Tenants, con el mismo patrón que AnadeSenalesInbound: con
        // FORCE ni el propietario evita la RLS, así que quita FORCE antes de contar. Solo puede el propietario de la tabla (o
        // un miembro con INHERIT del rol propietario); cualquier otro rol falla aquí, cerrado, como fallaría en el DROP
        // TABLE. La negativa por row_security_active es redundante con el código de hoy y queda como defensa. La guarda
        // exige correr dentro de la transacción de la migración (no con un guion generado con --no-transactions): si
        // aborta, el ALTER se deshace y la tabla queda con FORCE; si no, la tabla se borra a continuación.
        public static readonly string NegarDownConDatos =
            """
            LOCK TABLE public."PendientesValidacionInbound" IN ACCESS EXCLUSIVE MODE;
            ALTER TABLE ONLY public."PendientesValidacionInbound" NO FORCE ROW LEVEL SECURITY;
            DO $migracion$
            BEGIN
                IF pg_catalog.row_security_active('public."PendientesValidacionInbound"'::regclass) THEN
                    RAISE EXCEPTION 'AnadeIndicePendientesValidacionInbound no se revierte: el rol % sigue sujeto a la RLS de PendientesValidacionInbound y no vería las entradas de todos los Tenants.', current_user
                        USING ERRCODE = '42501';
                END IF;
                IF EXISTS (SELECT 1 FROM public."PendientesValidacionInbound") THEN
                    RAISE EXCEPTION 'AnadeIndicePendientesValidacionInbound no se revierte: hay entradas en el índice de pendientes, y revertir las borraría.';
                END IF;
            END
            $migracion$;
            """.ReplaceLineEndings("\n");

        public static readonly string QuitaDisparador =
            """
            DROP TRIGGER "TR_PendientesValidacionInbound_SoloAvanza" ON public."PendientesValidacionInbound";
            DROP FUNCTION public.pendiente_validacion_inbound_solo_avanza();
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
                    DocumentoOrigenId = table.Column<Guid>(type: "uuid", nullable: false),
                    TrabajadorOrigenId = table.Column<Guid>(type: "uuid", nullable: true),
                    TipoDocumentoId = table.Column<Guid>(type: "uuid", nullable: true),
                    IndexadoEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Estado = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    ResueltoEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PendientesValidacionInbound", x => x.Id);
                    table.CheckConstraint("CK_PendientesValidacionInbound_Estado", "\"Estado\" IN ('PendienteDeVeredicto', 'ConVeredicto', 'Retirado')");
                    table.CheckConstraint("CK_PendientesValidacionInbound_ResueltoNoAnterior", "\"ResueltoEnUtc\" IS NULL OR \"ResueltoEnUtc\" >= \"IndexadoEnUtc\"");
                    table.CheckConstraint("CK_PendientesValidacionInbound_ResueltoSegunEstado", "(\"Estado\" = 'PendienteDeVeredicto') = (\"ResueltoEnUtc\" IS NULL)");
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
                name: "IX_PendientesValidacionInbound_TenantId_ContratoAccesoId",
                table: "PendientesValidacionInbound",
                columns: new[] { "TenantId", "ContratoAccesoId" });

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

            migrationBuilder.Sql(TablaPendientes);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(NegarDownConDatos);
            migrationBuilder.Sql(QuitaDisparador);
            migrationBuilder.DropTable(
                name: "PendientesValidacionInbound");
        }
    }
}
