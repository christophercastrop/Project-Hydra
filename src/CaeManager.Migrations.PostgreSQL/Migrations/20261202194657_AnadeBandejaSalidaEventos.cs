using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <inheritdoc />
    public partial class AnadeBandejaSalidaEventos : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "EventosBandejaSalida",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Secuencia = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityAlwaysColumn),
                    Tipo = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    VersionEsquema = table.Column<short>(type: "smallint", nullable: false),
                    AgregadoId = table.Column<Guid>(type: "uuid", nullable: false),
                    Payload = table.Column<string>(type: "jsonb", nullable: false),
                    ClaveIdempotencia = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    OcurridoEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Estado = table.Column<short>(type: "smallint", nullable: false),
                    Intentos = table.Column<int>(type: "integer", nullable: false),
                    SiguienteIntentoEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ReclamadoHastaUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    DespachadoEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    UltimoError = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_EventosBandejaSalida", x => x.Id);
                    table.CheckConstraint("CK_EventosBandejaSalida_ClaveNoVacia", "btrim(\"ClaveIdempotencia\") <> ''");
                    table.CheckConstraint("CK_EventosBandejaSalida_Estado", "\"Estado\" IN (0, 1, 2)");
                    table.CheckConstraint("CK_EventosBandejaSalida_Intentos", "\"Intentos\" >= 0");
                    table.CheckConstraint("CK_EventosBandejaSalida_PayloadObjeto", "jsonb_typeof(\"Payload\") = 'object'");
                    table.CheckConstraint("CK_EventosBandejaSalida_TipoNoVacio", "btrim(\"Tipo\") <> ''");
                    table.CheckConstraint("CK_EventosBandejaSalida_VersionEsquema", "\"VersionEsquema\" > 0");
                });

            migrationBuilder.CreateTable(
                name: "ProcesamientosEventoBandejaSalida",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    EventoId = table.Column<Guid>(type: "uuid", nullable: false),
                    Suscriptor = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    SecuenciaEvento = table.Column<long>(type: "bigint", nullable: false),
                    ProcesadoEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ProcesamientosEventoBandejaSalida", x => x.Id);
                    table.CheckConstraint("CK_ProcesamientosEventoBandejaSalida_Suscriptor", "btrim(\"Suscriptor\") <> ''");
                    table.ForeignKey(
                        name: "FK_ProcesamientosEventoBandejaSalida_Evento",
                        column: x => x.EventoId,
                        principalTable: "EventosBandejaSalida",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_EventosBandejaSalida_Pendientes",
                table: "EventosBandejaSalida",
                columns: new[] { "TenantId", "SiguienteIntentoEnUtc", "Secuencia" },
                filter: "\"Estado\" = 0");

            migrationBuilder.CreateIndex(
                name: "UX_EventosBandejaSalida_Clave",
                table: "EventosBandejaSalida",
                columns: new[] { "TenantId", "Tipo", "ClaveIdempotencia" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ProcesamientosEventoBandejaSalida_Suscriptor",
                table: "ProcesamientosEventoBandejaSalida",
                columns: new[] { "TenantId", "Suscriptor", "SecuenciaEvento" });

            migrationBuilder.CreateIndex(
                name: "UX_ProcesamientosEventoBandejaSalida_EventoSuscriptor",
                table: "ProcesamientosEventoBandejaSalida",
                columns: new[] { "EventoId", "Suscriptor" },
                unique: true);

            // RLS con el patrón de PlantillasCredencial: aislamiento por Tenant propietario, forzada, con el contexto firmado.
            // Sin Tenant fijado, app_ctx_tenant_id() es NULL y no se ve ninguna fila: el despachador recorre los Tenants uno a
            // uno, nunca una consulta que cruce Tenants (diseño REC-022, § 5.2).
            // - cae_app_runtime: registra el hecho (INSERT) y lo despacha (UPDATE solo de las columnas del despacho; el hecho
            //   es inmutable). En la tabla de procesamientos solo inserta: una marca de procesado no cambia. Sin DELETE en
            //   ninguna: la retención de los despachados es un incremento propio.
            // - cae_app_aprovisionamiento: solo registra eventos, porque las altas que una Sesión Privilegiada de Soporte
            //   TALVEG ejecuta con ese rol los escribirán en su transacción; sin el permiso se revertirían enteras. SELECT por el
            //   RETURNING de la Secuencia. No despacha.
            // - cae_app_soporte: nada.
            foreach (var tabla in new[] { "EventosBandejaSalida", "ProcesamientosEventoBandejaSalida" })
            {
                migrationBuilder.Sql($"""
                    ALTER TABLE public."{tabla}" ENABLE ROW LEVEL SECURITY;
                    ALTER TABLE ONLY public."{tabla}" FORCE ROW LEVEL SECURITY;
                    CREATE POLICY aislamiento_tenant ON public."{tabla}"
                        USING ("TenantId" = (SELECT public.app_ctx_tenant_id()))
                        WITH CHECK ("TenantId" = (SELECT public.app_ctx_tenant_id()));
                    REVOKE ALL ON TABLE public."{tabla}" FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
                    GRANT SELECT, INSERT ON TABLE public."{tabla}" TO cae_app_runtime;
                    """);
            }

            migrationBuilder.Sql("""
                GRANT UPDATE ("Estado", "Intentos", "SiguienteIntentoEnUtc", "ReclamadoHastaUtc", "DespachadoEnUtc", "UltimoError")
                    ON TABLE public."EventosBandejaSalida" TO cae_app_runtime;
                GRANT SELECT, INSERT ON TABLE public."EventosBandejaSalida" TO cae_app_aprovisionamiento;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ProcesamientosEventoBandejaSalida");

            migrationBuilder.DropTable(
                name: "EventosBandejaSalida");
        }
    }
}
