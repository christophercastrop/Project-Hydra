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
    /// <c>VeredictosInbound</c> vive en el Tenant TCE. Nace sin consumidor y por eso sin escritura: runtime solo tiene SELECT,
    /// como la reserva de la traza (<c>AnadeReservaDeLecturaInbound</c>). El INSERT y el UPDATE de las columnas de la
    /// transición (<c>Estado</c>, <c>DeshechoEnUtc</c>, <c>MaterializadoEnUtc</c>, <c>DescartadoEnUtc</c>, <c>EvidenciaId</c>)
    /// llegan con la PR que los usa, junto a su Command con comprobación de cartera. Nunca DELETE, como
    /// <c>EvidenciasInbound</c>: un veredicto deshecho se conserva como hecho. Soporte TALVEG: SELECT dentro del Tenant de su
    /// contexto, como en <c>EvidenciasInbound</c>. Aprovisionamiento: nada.
    /// </para>
    /// <para>
    /// El disparador <c>TR_VeredictosInbound_SoloAvanza</c>, sin SECURITY DEFINER y para cualquier rol, fija las reglas para
    /// el día que haya escritura. La fila nace en ventana y avanza una sola vez, a Deshecho, a Materializado o a Descartado;
    /// no cambia nada más. El veredicto lo registra el usuario del contexto firmado, y solo ese usuario lo deshace (el «mismo
    /// Gestor CAE» del plan); sin usuario en el contexto, falla cerrado. La ventana se mide con el reloj de la base
    /// (<c>clock_timestamp()</c>). El veredicto nace con la hora de ahora, con 5 s de tolerancia por el desfase entre la
    /// aplicación y la base. Deshacerlo exige llegar como mucho a <c>EfectivoDesdeUtc</c> (≤ 10 s, R-2), y materializarlo o
    /// descartarlo, haberlo pasado (&gt; 10 s). La hora de cada transición es también la de ahora, con la misma tolerancia.
    /// Descartado es la salida de un veredicto cuyos efectos ya no pueden aplicarse: sin ella, quedaría en ventana y bloquearía
    /// su par. Cada guarda lanza su propio error (<c>CONSTRAINT</c> del RAISE), para que cada prueba distinga la suya. Los CHECK
    /// fijan la ventana de 10 s y la coherencia de cada estado. La FK hacia la evidencia lleva el par (contrato, Documento
    /// original): la evidencia es la del mismo par.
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
            GRANT SELECT ON TABLE public."VeredictosInbound" TO cae_app_runtime;
            GRANT SELECT ON TABLE public."VeredictosInbound" TO cae_app_soporte;

            CREATE FUNCTION public.veredicto_inbound_solo_avanza() RETURNS trigger
                LANGUAGE plpgsql
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
            BEGIN
                IF TG_OP = 'INSERT' THEN
                    IF NEW."Estado" IS DISTINCT FROM 'EnVentana' THEN
                        RAISE EXCEPTION 'El veredicto % nace en su ventana de Deshacer.', NEW."Id"
                            USING ERRCODE = 'check_violation', CONSTRAINT = 'TR_VeredictosInbound_NaceEnVentana';
                    END IF;
                    IF NEW."RegistradoPorUsuarioId" IS DISTINCT FROM public.app_ctx_usuario_id() THEN
                        RAISE EXCEPTION 'El veredicto lo registra el usuario del contexto.'
                            USING ERRCODE = '42501', CONSTRAINT = 'TR_VeredictosInbound_Autor';
                    END IF;
                    IF NEW."RegistradoEnUtc" IS NULL
                       OR NEW."RegistradoEnUtc" < pg_catalog.clock_timestamp() - interval '5 seconds'
                       OR NEW."RegistradoEnUtc" > pg_catalog.clock_timestamp() + interval '5 seconds' THEN
                        RAISE EXCEPTION 'El veredicto % se registra con la hora de ahora: su ventana empieza al registrarlo.', NEW."Id"
                            USING ERRCODE = 'check_violation', CONSTRAINT = 'TR_VeredictosInbound_HoraRegistro';
                    END IF;
                    RETURN NEW;
                END IF;
                IF OLD."Estado" IS DISTINCT FROM 'EnVentana' THEN
                    RAISE EXCEPTION 'El veredicto % ya no está en su ventana: la fila ya no cambia.', OLD."Id"
                        USING ERRCODE = 'check_violation', CONSTRAINT = 'TR_VeredictosInbound_Terminal';
                END IF;
                IF NEW."Id" IS DISTINCT FROM OLD."Id"
                   OR NEW."TenantId" IS DISTINCT FROM OLD."TenantId"
                   OR NEW."ContratoAccesoId" IS DISTINCT FROM OLD."ContratoAccesoId"
                   OR NEW."TenantOrigenId" IS DISTINCT FROM OLD."TenantOrigenId"
                   OR NEW."DocumentoOrigenId" IS DISTINCT FROM OLD."DocumentoOrigenId"
                   OR NEW."HuellaOriginalSha256" IS DISTINCT FROM OLD."HuellaOriginalSha256"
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
                    RAISE EXCEPTION 'El veredicto % solo cambia al deshacerse, al materializarse o al descartarse.', OLD."Id"
                        USING ERRCODE = 'check_violation', CONSTRAINT = 'TR_VeredictosInbound_Congelado';
                END IF;
                IF NEW."Estado" = 'Deshecho' THEN
                    IF OLD."RegistradoPorUsuarioId" IS DISTINCT FROM public.app_ctx_usuario_id() THEN
                        RAISE EXCEPTION 'Solo quien dio el veredicto % lo deshace.', OLD."Id"
                            USING ERRCODE = '42501', CONSTRAINT = 'TR_VeredictosInbound_Autor';
                    END IF;
                    IF NOT (pg_catalog.clock_timestamp() <= OLD."EfectivoDesdeUtc") THEN
                        RAISE EXCEPTION 'El plazo para deshacer el veredicto % ha pasado.', OLD."Id"
                            USING ERRCODE = 'check_violation', CONSTRAINT = 'TR_VeredictosInbound_PlazoDeshacer';
                    END IF;
                    IF NOT (NEW."DeshechoEnUtc" >= pg_catalog.clock_timestamp() - interval '5 seconds'
                            AND NEW."DeshechoEnUtc" <= pg_catalog.clock_timestamp() + interval '5 seconds') THEN
                        RAISE EXCEPTION 'El veredicto % se deshace con la hora de ahora.', OLD."Id"
                            USING ERRCODE = 'check_violation', CONSTRAINT = 'TR_VeredictosInbound_HoraDeshacer';
                    END IF;
                ELSIF NEW."Estado" = 'Materializado' THEN
                    IF NOT (pg_catalog.clock_timestamp() > OLD."EfectivoDesdeUtc") THEN
                        RAISE EXCEPTION 'El veredicto % no se materializa antes de que acabe su ventana.', OLD."Id"
                            USING ERRCODE = 'check_violation', CONSTRAINT = 'TR_VeredictosInbound_MaterializarEnVentana';
                    END IF;
                    IF NOT (NEW."MaterializadoEnUtc" >= pg_catalog.clock_timestamp() - interval '5 seconds'
                            AND NEW."MaterializadoEnUtc" <= pg_catalog.clock_timestamp() + interval '5 seconds') THEN
                        RAISE EXCEPTION 'El veredicto % se materializa con la hora de ahora.', OLD."Id"
                            USING ERRCODE = 'check_violation', CONSTRAINT = 'TR_VeredictosInbound_HoraMaterializar';
                    END IF;
                ELSIF NEW."Estado" = 'Descartado' THEN
                    IF NOT (pg_catalog.clock_timestamp() > OLD."EfectivoDesdeUtc") THEN
                        RAISE EXCEPTION 'El veredicto % no se descarta antes de que acabe su ventana: dentro de ella se deshace.', OLD."Id"
                            USING ERRCODE = 'check_violation', CONSTRAINT = 'TR_VeredictosInbound_DescartarEnVentana';
                    END IF;
                    IF NOT (NEW."DescartadoEnUtc" >= pg_catalog.clock_timestamp() - interval '5 seconds'
                            AND NEW."DescartadoEnUtc" <= pg_catalog.clock_timestamp() + interval '5 seconds') THEN
                        RAISE EXCEPTION 'El veredicto % se descarta con la hora de ahora.', OLD."Id"
                            USING ERRCODE = 'check_violation', CONSTRAINT = 'TR_VeredictosInbound_HoraDescartar';
                    END IF;
                END IF;
                RETURN NEW;
            END;
            $$;
            REVOKE ALL ON FUNCTION public.veredicto_inbound_solo_avanza() FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
            CREATE TRIGGER "TR_VeredictosInbound_SoloAvanza" BEFORE INSERT OR UPDATE ON public."VeredictosInbound" FOR EACH ROW EXECUTE FUNCTION public.veredicto_inbound_solo_avanza();
            """.ReplaceLineEndings("\n");

        // El Down no borra veredictos: si hay alguno, se niega, con la forma (A) de GuardasDelDownVenTodasLasFilasTests
        // (precedente: AnadeSenalesInbound). Revertir con veredictos en ventana perdería decisiones del Gestor CAE que aún no
        // tienen evidencia. Solo corre en READ COMMITTED, como AnadeReservaDeLecturaInbound: con una instantánea fijada antes
        // del candado, el EXISTS no vería un veredicto confirmado entre medias y el DROP lo borraría.
        public static readonly string NegarDownConDatos =
            """
            DO $aislamiento$
            BEGIN
                IF pg_catalog.current_setting('transaction_isolation') <> 'read committed' THEN
                    RAISE EXCEPTION 'AnadeVeredictosInbound solo se revierte en READ COMMITTED: con otra instantánea no vería los veredictos confirmados antes del candado.' USING ERRCODE = '25000';
                END IF;
            END
            $aislamiento$;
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
                name: "AK_EvidenciasInbound_TenantId_ContratoAccesoId_DocumentoOrigen~",
                table: "EvidenciasInbound",
                columns: new[] { "TenantId", "ContratoAccesoId", "DocumentoOrigenId", "Id" });

            migrationBuilder.CreateTable(
                name: "VeredictosInbound",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ContratoAccesoId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantOrigenId = table.Column<Guid>(type: "uuid", nullable: false),
                    DocumentoOrigenId = table.Column<Guid>(type: "uuid", nullable: false),
                    HuellaOriginalSha256 = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: true),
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
                    DescartadoEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    EvidenciaId = table.Column<Guid>(type: "uuid", nullable: true),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_VeredictosInbound", x => x.Id);
                    table.CheckConstraint("CK_VeredictosInbound_Estado", "\"Estado\" IN ('EnVentana', 'Deshecho', 'Materializado', 'Descartado')");
                    table.CheckConstraint("CK_VeredictosInbound_EstadoCoherente", "(\"Estado\" = 'EnVentana' AND \"DeshechoEnUtc\" IS NULL AND \"MaterializadoEnUtc\" IS NULL AND \"EvidenciaId\" IS NULL AND \"DescartadoEnUtc\" IS NULL) OR (\"Estado\" = 'Deshecho' AND \"DeshechoEnUtc\" IS NOT NULL AND \"DeshechoEnUtc\" >= \"RegistradoEnUtc\" AND \"DeshechoEnUtc\" <= \"EfectivoDesdeUtc\" AND \"MaterializadoEnUtc\" IS NULL AND \"EvidenciaId\" IS NULL AND \"DescartadoEnUtc\" IS NULL) OR (\"Estado\" = 'Materializado' AND \"MaterializadoEnUtc\" IS NOT NULL AND \"MaterializadoEnUtc\" > \"EfectivoDesdeUtc\" AND \"EvidenciaId\" IS NOT NULL AND \"DeshechoEnUtc\" IS NULL AND \"DescartadoEnUtc\" IS NULL) OR (\"Estado\" = 'Descartado' AND \"DescartadoEnUtc\" IS NOT NULL AND \"DescartadoEnUtc\" > \"EfectivoDesdeUtc\" AND \"DeshechoEnUtc\" IS NULL AND \"MaterializadoEnUtc\" IS NULL AND \"EvidenciaId\" IS NULL)");
                    table.CheckConstraint("CK_VeredictosInbound_HuellaOriginal", "\"HuellaOriginalSha256\" IS NULL OR \"HuellaOriginalSha256\" ~ '^[0-9a-f]{64}$'");
                    table.CheckConstraint("CK_VeredictosInbound_OrigenEnOtroTenant", "\"TenantOrigenId\" <> \"TenantId\"");
                    table.CheckConstraint("CK_VeredictosInbound_Rechazo", "(\"Tipo\" = 'Validado' AND \"CausaRechazo\" IS NULL AND \"MotivoRechazo\" IS NULL) OR (\"Tipo\" = 'Rechazado' AND \"CausaRechazo\" IS NOT NULL AND \"CausaRechazo\" IN ('Ilegible', 'DocumentoEquivocado', 'DatosErroneos', 'CaducadoAlPresentar', 'FaltaFirmaOSello', 'FormatoNoAdmitido', 'Otro', 'Incompleto') AND \"MotivoRechazo\" IS NOT NULL AND \"MotivoRechazo\" ~ '[^[:space:]\\u0085\\u00a0\\u1680\\u2000-\\u200a\\u2028\\u2029\\u202f\\u205f\\u3000]')");
                    table.CheckConstraint("CK_VeredictosInbound_Tipo", "\"Tipo\" IN ('Validado', 'Rechazado')");
                    table.CheckConstraint("CK_VeredictosInbound_VencimientoNoAnteriorAEmision", "\"FechaVencimientoVista\" IS NULL OR \"FechaVencimientoVista\" >= \"FechaEmisionVista\"");
                    table.CheckConstraint("CK_VeredictosInbound_Ventana", "\"EfectivoDesdeUtc\" = \"RegistradoEnUtc\" + interval '10 seconds'");
                    table.CheckConstraint("CK_VeredictosInbound_Via", "\"Via\" IN ('Manual', 'Lote')");
                    table.ForeignKey(
                        name: "FK_VeredictosInbound_ContratosAcceso_TenantId_ContratoAccesoId",
                        columns: x => new { x.TenantId, x.ContratoAccesoId },
                        principalTable: "ContratosAcceso",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_VeredictosInbound_EvidenciasInbound_DelMismoPar",
                        columns: x => new { x.TenantId, x.ContratoAccesoId, x.DocumentoOrigenId, x.EvidenciaId },
                        principalTable: "EvidenciasInbound",
                        principalColumns: new[] { "TenantId", "ContratoAccesoId", "DocumentoOrigenId", "Id" },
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
                name: "IX_VeredictosInbound_TenantId_ContratoAccesoId_DocumentoOrigen~",
                table: "VeredictosInbound",
                columns: new[] { "TenantId", "ContratoAccesoId", "DocumentoOrigenId", "EvidenciaId" });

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
                name: "AK_EvidenciasInbound_TenantId_ContratoAccesoId_DocumentoOrigen~",
                table: "EvidenciasInbound");
        }
    }
}
