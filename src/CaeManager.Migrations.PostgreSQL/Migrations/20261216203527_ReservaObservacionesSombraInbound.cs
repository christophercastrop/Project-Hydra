using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <inheritdoc />
    public partial class ReservaObservacionesSombraInbound : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ObservacionesSombraInbound",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ContratoAccesoId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantOrigenId = table.Column<Guid>(type: "uuid", nullable: false),
                    DocumentoOrigenId = table.Column<Guid>(type: "uuid", nullable: false),
                    TipoDocumentoId = table.Column<Guid>(type: "uuid", nullable: false),
                    HuellaOriginalSha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    FechaEmision = table.Column<DateOnly>(type: "date", nullable: false),
                    FechaVencimiento = table.Column<DateOnly>(type: "date", nullable: true),
                    VersionReglas = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Modelo = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    VersionPrompt = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    PropuestaEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, defaultValueSql: "clock_timestamp()"),
                    Propuesta = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    Motivo = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    OcultaAlGestorCae = table.Column<bool>(type: "boolean", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ObservacionesSombraInbound", x => x.Id);
                    table.CheckConstraint("CK_ObservacionesSombra_Metodo", "\"VersionReglas\" COLLATE \"C\" ~ '^[!-~]+$'\nAND ((\"Modelo\" IS NULL AND \"VersionPrompt\" IS NULL AND \"Motivo\" <> 'PropuestaModelo')\n    OR (\"Modelo\" IS NOT NULL AND \"VersionPrompt\" IS NOT NULL AND \"Motivo\" = 'PropuestaModelo'\n        AND \"Modelo\" COLLATE \"C\" ~ '^[!-~]+$' AND \"VersionPrompt\" COLLATE \"C\" ~ '^[!-~]+$'))");
                    table.CheckConstraint("CK_ObservacionesSombra_Original", "\"TenantOrigenId\" <> \"TenantId\" AND \"TenantOrigenId\" <> '00000000-0000-0000-0000-000000000000'\nAND \"DocumentoOrigenId\" <> '00000000-0000-0000-0000-000000000000'\nAND \"HuellaOriginalSha256\" COLLATE \"C\" ~ '^[0-9a-f]{64}$'");
                    table.CheckConstraint("CK_ObservacionesSombra_Propuesta", "(\"Motivo\" = 'PropuestaModelo' AND \"Propuesta\" IN ('Abstenerse','Validar','Rechazar','Incompleto'))\nOR (\"Motivo\" = 'Coincidencia' AND \"Propuesta\" = 'Validar')\nOR (\"Propuesta\" = 'Abstenerse' AND \"Motivo\" IN\n    ('SinLectura','OtroOriginal','AnalisisPosterior','PerfilNoCompatible','FirmaInsuficiente',\n     'DatosSinConfirmar','FechaNoCoincidente','FueraDeVigencia','PeriodoNoCoincidente','CriteriosPendientes'))");
                    table.ForeignKey(
                        name: "FK_ObservacionesSombraInbound_ContratosAcceso_TenantId_Contrat~",
                        columns: x => new { x.TenantId, x.ContratoAccesoId },
                        principalTable: "ContratosAcceso",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ObservacionesSombraInbound_TiposDocumento_TenantId_TipoDocu~",
                        columns: x => new { x.TenantId, x.TipoDocumentoId },
                        principalTable: "TiposDocumento",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ObservacionesSombra_TipoFecha",
                table: "ObservacionesSombraInbound",
                columns: new[] { "TenantId", "TipoDocumentoId", "PropuestaEnUtc" });

            migrationBuilder.CreateIndex(
                name: "UX_ObservacionesSombra_Variante",
                table: "ObservacionesSombraInbound",
                columns: new[] { "TenantId", "ContratoAccesoId", "TenantOrigenId", "DocumentoOrigenId", "TipoDocumentoId", "HuellaOriginalSha256", "FechaEmision", "FechaVencimiento", "VersionReglas", "Modelo", "VersionPrompt", "OcultaAlGestorCae", "Propuesta" },
                unique: true)
                .Annotation("Npgsql:NullsDistinct", false);

            migrationBuilder.Sql("""
                ALTER TABLE public."ObservacionesSombraInbound" ENABLE ROW LEVEL SECURITY;
                ALTER TABLE ONLY public."ObservacionesSombraInbound" FORCE ROW LEVEL SECURITY;
                CREATE POLICY aislamiento_tenant ON public."ObservacionesSombraInbound"
                    USING ("TenantId" = (SELECT public.app_ctx_tenant_id()))
                    WITH CHECK ("TenantId" = (SELECT public.app_ctx_tenant_id()));
                -- La exportación usa un contexto firmado sin usuario. Una sesión interactiva no lee la muestra ciega.
                CREATE POLICY solo_sistema ON public."ObservacionesSombraInbound" AS RESTRICTIVE FOR SELECT
                    USING ((SELECT public.app_ctx_valido()) AND (SELECT public.app_ctx_usuario_id()) IS NULL);
                REVOKE ALL ON TABLE public."ObservacionesSombraInbound"
                    FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
                -- ExportacionCompletaTenant recorre todas las entidades del Tenant con la identidad de runtime.
                GRANT SELECT ON TABLE public."ObservacionesSombraInbound" TO cae_app_runtime;
                """.ReplaceLineEndings("\n"));
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $aislamiento$
                BEGIN
                    IF pg_catalog.current_setting('transaction_isolation') <> 'read committed' THEN
                        RAISE EXCEPTION 'La reversión de ObservacionesSombraInbound requiere READ COMMITTED.'
                            USING ERRCODE = '25000';
                    END IF;
                END
                $aislamiento$;
                LOCK TABLE public."ObservacionesSombraInbound" IN ACCESS EXCLUSIVE MODE;
                ALTER TABLE ONLY public."ObservacionesSombraInbound" NO FORCE ROW LEVEL SECURITY;
                DO $migracion$
                BEGIN
                    IF pg_catalog.row_security_active('public."ObservacionesSombraInbound"'::regclass) THEN
                        RAISE EXCEPTION 'No se puede comprobar la tabla completa con RLS activa.' USING ERRCODE = '42501';
                    END IF;
                    IF EXISTS (SELECT 1 FROM public."ObservacionesSombraInbound") THEN
                        RAISE EXCEPTION 'La reversión eliminaría observaciones en sombra de Tenants TCE.';
                    END IF;
                END
                $migracion$;
                """.ReplaceLineEndings("\n"));

            migrationBuilder.DropTable(
                name: "ObservacionesSombraInbound");
        }
    }
}
