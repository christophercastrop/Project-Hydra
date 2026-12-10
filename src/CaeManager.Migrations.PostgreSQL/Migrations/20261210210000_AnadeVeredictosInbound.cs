using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>
    /// B-22 (R-2; plan de backend de Inbound del 2026-11-14, § 2 y § 4; DECISION_LOG 2026-12-10): esquema del veredicto previo a
    /// la copia. Sin lógica de Application: el registro del veredicto, DeshacerVeredictoCommand y la materialización a los
    /// 10 s son la PR siguiente.
    /// <para>
    /// <c>VeredictosInbound</c> vive en el Tenant TCE. Runtime: SELECT, INSERT y UPDATE solo de las columnas de la transición
    /// (<c>Estado</c>, <c>DeshechoEnUtc</c>, <c>MaterializadoEnUtc</c>, <c>EvidenciaId</c>); sin DELETE, como
    /// <c>EvidenciasInbound</c>: un veredicto deshecho se conserva como hecho. Soporte TALVEG: SELECT dentro del Tenant de su
    /// contexto, como en <c>EvidenciasInbound</c>. Aprovisionamiento: nada.
    /// </para>
    /// <para>
    /// El disparador <c>TR_VeredictosInbound_SoloAvanza</c>, sin SECURITY DEFINER y para cualquier rol: la fila nace en
    /// ventana, avanza una sola vez a Deshecho o a Materializado y no cambia nada más. Un veredicto manual lo registra el
    /// usuario del contexto firmado, y solo ese usuario lo deshace (el «mismo Gestor CAE» del plan); sin usuario en el
    /// contexto, falla cerrado. La ventana y la coherencia de cada estado las fijan los CHECK.
    /// </para>
    /// </summary>
    public partial class AnadeVeredictosInbound : Migration
    {
        public static readonly string TablaVeredictos =
            """
            ALTER TABLE public."VeredictosInbound" ENABLE ROW LEVEL SECURITY;
            ALTER TABLE ONLY public."VeredictosInbound" FORCE ROW LEVEL SECURITY;
            CREATE POLICY aislamiento_tenant ON public."VeredictosInbound"
                USING ("TenantId" = (SELECT public.app_ctx_tenant_id()))
                WITH CHECK ("TenantId" = (SELECT public.app_ctx_tenant_id()));
            REVOKE ALL ON TABLE public."VeredictosInbound" FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
            GRANT SELECT, INSERT ON TABLE public."VeredictosInbound" TO cae_app_runtime;
            GRANT UPDATE ("Estado", "DeshechoEnUtc", "MaterializadoEnUtc", "EvidenciaId") ON TABLE public."VeredictosInbound" TO cae_app_runtime;
            GRANT SELECT ON TABLE public."VeredictosInbound" TO cae_app_soporte;

            CREATE FUNCTION public.veredicto_inbound_solo_avanza() RETURNS trigger
                LANGUAGE plpgsql
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
            BEGIN
                IF TG_OP = 'INSERT' THEN
                    IF NEW."Estado" IS DISTINCT FROM 'EnVentana' THEN
                        RAISE EXCEPTION 'El veredicto % nace en su ventana de Deshacer.', NEW."Id"
                            USING ERRCODE = 'check_violation';
                    END IF;
                    IF NEW."Via" = 'Manual' AND NEW."RegistradoPorUsuarioId" IS DISTINCT FROM public.app_ctx_usuario_id() THEN
                        RAISE EXCEPTION 'Un veredicto manual lo registra el usuario del contexto.'
                            USING ERRCODE = '42501';
                    END IF;
                    RETURN NEW;
                END IF;
                IF OLD."Estado" IS DISTINCT FROM 'EnVentana' THEN
                    RAISE EXCEPTION 'El veredicto % ya no está en su ventana: la fila ya no cambia.', OLD."Id"
                        USING ERRCODE = 'check_violation';
                END IF;
                IF NEW."Id" IS DISTINCT FROM OLD."Id"
                   OR NEW."TenantId" IS DISTINCT FROM OLD."TenantId"
                   OR NEW."ContratoAccesoId" IS DISTINCT FROM OLD."ContratoAccesoId"
                   OR NEW."DocumentoOrigenId" IS DISTINCT FROM OLD."DocumentoOrigenId"
                   OR NEW."TipoDocumentoId" IS DISTINCT FROM OLD."TipoDocumentoId"
                   OR NEW."Tipo" IS DISTINCT FROM OLD."Tipo"
                   OR NEW."Via" IS DISTINCT FROM OLD."Via"
                   OR NEW."CausaRechazo" IS DISTINCT FROM OLD."CausaRechazo"
                   OR NEW."MotivoRechazo" IS DISTINCT FROM OLD."MotivoRechazo"
                   OR NEW."FechaEmisionVista" IS DISTINCT FROM OLD."FechaEmisionVista"
                   OR NEW."FechaVencimientoVista" IS DISTINCT FROM OLD."FechaVencimientoVista"
                   OR NEW."RegistradoPorUsuarioId" IS DISTINCT FROM OLD."RegistradoPorUsuarioId"
                   OR NEW."RegistradoEnUtc" IS DISTINCT FROM OLD."RegistradoEnUtc"
                   OR NEW."EfectivoDesdeUtc" IS DISTINCT FROM OLD."EfectivoDesdeUtc"
                THEN
                    RAISE EXCEPTION 'El veredicto % solo cambia al deshacerse o al materializarse.', OLD."Id"
                        USING ERRCODE = 'check_violation';
                END IF;
                IF NEW."Estado" = 'Deshecho' AND OLD."RegistradoPorUsuarioId" IS DISTINCT FROM public.app_ctx_usuario_id() THEN
                    RAISE EXCEPTION 'Solo quien dio el veredicto % lo deshace.', OLD."Id"
                        USING ERRCODE = '42501';
                END IF;
                RETURN NEW;
            END;
            $$;
            REVOKE ALL ON FUNCTION public.veredicto_inbound_solo_avanza() FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
            CREATE TRIGGER "TR_VeredictosInbound_SoloAvanza" BEFORE INSERT OR UPDATE ON public."VeredictosInbound" FOR EACH ROW EXECUTE FUNCTION public.veredicto_inbound_solo_avanza();
            """.ReplaceLineEndings("\n");

        // El Down no borra veredictos: si hay alguno, se niega, con la forma (A) de GuardasDelDownVenTodasLasFilasTests
        // (precedente: AnadeSenalesInbound). Revertir con veredictos en ventana perdería decisiones del Gestor CAE que aún no
        // tienen evidencia.
        public static readonly string NegarDownConDatos =
            """
            LOCK TABLE public."VeredictosInbound" IN ACCESS EXCLUSIVE MODE;
            ALTER TABLE ONLY public."VeredictosInbound" NO FORCE ROW LEVEL SECURITY;
            DO $migracion$
            BEGIN
                IF pg_catalog.row_security_active('public."VeredictosInbound"'::regclass) THEN
                    RAISE EXCEPTION 'AnadeVeredictosInbound no se revierte: el rol % sigue sujeto a la RLS de VeredictosInbound y no vería los veredictos de todos los Tenants.', current_user
                        USING ERRCODE = '42501';
                END IF;
                IF EXISTS (SELECT 1 FROM public."VeredictosInbound") THEN
                    RAISE EXCEPTION 'AnadeVeredictosInbound no se revierte: hay veredictos de Tenants TCE, y revertir los borraría.';
                END IF;
            END
            $migracion$;
            """.ReplaceLineEndings("\n");

        public static readonly string QuitaDisparador =
            """
            DROP TRIGGER "TR_VeredictosInbound_SoloAvanza" ON public."VeredictosInbound";
            DROP FUNCTION public.veredicto_inbound_solo_avanza();
            """.ReplaceLineEndings("\n");

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddUniqueConstraint(
                name: "AK_EvidenciasInbound_TenantId_Id",
                table: "EvidenciasInbound",
                columns: new[] { "TenantId", "Id" });

            migrationBuilder.CreateTable(
                name: "VeredictosInbound",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ContratoAccesoId = table.Column<Guid>(type: "uuid", nullable: false),
                    DocumentoOrigenId = table.Column<Guid>(type: "uuid", nullable: false),
                    TipoDocumentoId = table.Column<Guid>(type: "uuid", nullable: false),
                    Tipo = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    Via = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    CausaRechazo = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: true),
                    MotivoRechazo = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    FechaEmisionVista = table.Column<DateOnly>(type: "date", nullable: false),
                    FechaVencimientoVista = table.Column<DateOnly>(type: "date", nullable: true),
                    RegistradoPorUsuarioId = table.Column<Guid>(type: "uuid", nullable: false),
                    RegistradoEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    EfectivoDesdeUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Estado = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    DeshechoEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    MaterializadoEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    EvidenciaId = table.Column<Guid>(type: "uuid", nullable: true),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_VeredictosInbound", x => x.Id);
                    table.CheckConstraint("CK_VeredictosInbound_Estado", "\"Estado\" IN ('EnVentana', 'Deshecho', 'Materializado')");
                    table.CheckConstraint("CK_VeredictosInbound_EstadoCoherente", "(\"Estado\" = 'EnVentana' AND \"DeshechoEnUtc\" IS NULL AND \"MaterializadoEnUtc\" IS NULL AND \"EvidenciaId\" IS NULL) OR (\"Estado\" = 'Deshecho' AND \"DeshechoEnUtc\" IS NOT NULL AND \"DeshechoEnUtc\" < \"EfectivoDesdeUtc\" AND \"MaterializadoEnUtc\" IS NULL AND \"EvidenciaId\" IS NULL) OR (\"Estado\" = 'Materializado' AND \"MaterializadoEnUtc\" IS NOT NULL AND \"MaterializadoEnUtc\" >= \"EfectivoDesdeUtc\" AND \"EvidenciaId\" IS NOT NULL AND \"DeshechoEnUtc\" IS NULL)");
                    table.CheckConstraint("CK_VeredictosInbound_Rechazo", "(\"Tipo\" = 'Validado' AND \"CausaRechazo\" IS NULL AND \"MotivoRechazo\" IS NULL) OR (\"Tipo\" = 'Rechazado' AND \"CausaRechazo\" IN ('Ilegible', 'DocumentoEquivocado', 'DatosErroneos', 'CaducadoAlPresentar', 'FaltaFirmaOSello', 'FormatoNoAdmitido', 'Otro', 'Incompleto') AND \"MotivoRechazo\" IS NOT NULL AND btrim(\"MotivoRechazo\") <> '')");
                    table.CheckConstraint("CK_VeredictosInbound_Tipo", "\"Tipo\" IN ('Validado', 'Rechazado')");
                    table.CheckConstraint("CK_VeredictosInbound_VencimientoNoAnteriorAEmision", "\"FechaVencimientoVista\" IS NULL OR \"FechaVencimientoVista\" >= \"FechaEmisionVista\"");
                    table.CheckConstraint("CK_VeredictosInbound_Ventana", "\"EfectivoDesdeUtc\" = \"RegistradoEnUtc\" + interval '10 seconds'");
                    table.CheckConstraint("CK_VeredictosInbound_Via", "\"Via\" IN ('Manual', 'Lote', 'Sistema', 'Convalidado')");
                    table.ForeignKey(
                        name: "FK_VeredictosInbound_ContratosAcceso_TenantId_ContratoAccesoId",
                        columns: x => new { x.TenantId, x.ContratoAccesoId },
                        principalTable: "ContratosAcceso",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_VeredictosInbound_EvidenciasInbound_TenantId_EvidenciaId",
                        columns: x => new { x.TenantId, x.EvidenciaId },
                        principalTable: "EvidenciasInbound",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_VeredictosInbound_TiposDocumento_TenantId_TipoDocumentoId",
                        columns: x => new { x.TenantId, x.TipoDocumentoId },
                        principalTable: "TiposDocumento",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_VeredictosInbound_EnVentanaPorVencimiento",
                table: "VeredictosInbound",
                columns: new[] { "TenantId", "EfectivoDesdeUtc" },
                filter: "\"Estado\" = 'EnVentana'");

            migrationBuilder.CreateIndex(
                name: "IX_VeredictosInbound_TenantId_EvidenciaId",
                table: "VeredictosInbound",
                columns: new[] { "TenantId", "EvidenciaId" });

            migrationBuilder.CreateIndex(
                name: "IX_VeredictosInbound_TenantId_TipoDocumentoId",
                table: "VeredictosInbound",
                columns: new[] { "TenantId", "TipoDocumentoId" });

            migrationBuilder.CreateIndex(
                name: "IX_VeredictosInbound_UnoEnVentana",
                table: "VeredictosInbound",
                columns: new[] { "TenantId", "ContratoAccesoId", "DocumentoOrigenId" },
                unique: true,
                filter: "\"Estado\" = 'EnVentana'");

            migrationBuilder.Sql(TablaVeredictos);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(NegarDownConDatos);
            migrationBuilder.Sql(QuitaDisparador);

            migrationBuilder.DropTable(
                name: "VeredictosInbound");

            migrationBuilder.DropUniqueConstraint(
                name: "AK_EvidenciasInbound_TenantId_Id",
                table: "EvidenciasInbound");
        }
    }
}
