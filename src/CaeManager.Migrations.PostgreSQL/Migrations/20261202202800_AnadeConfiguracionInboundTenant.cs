using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <inheritdoc />
    public partial class AnadeConfiguracionInboundTenant : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ConfiguracionesInboundTenant",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    NumeroVersion = table.Column<int>(type: "integer", nullable: false),
                    ModoDocumentoCaducado = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    ModoContratoFinalizado = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    ModoNuevaVersionInformacionCentro = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    ModoAltaDeSujeto = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    ModoAccidenteOParalizacion = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    ModoPermisoDeTrabajoAbierto = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    ModoCambioDeActividadOCentro = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    ModoRequisitoQueBloqueaPagoIncumplido = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    ModoSlaDeValidacionRoto = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    ModoCierreDelDia = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    AltaPorCif = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    Version = table.Column<Guid>(type: "uuid", nullable: false),
                    CreadoEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    EstaEliminado = table.Column<bool>(type: "boolean", nullable: false),
                    EliminadoEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    EliminadoPorUsuarioId = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ConfiguracionesInboundTenant", x => x.Id);
                    table.UniqueConstraint("AK_ConfiguracionesInboundTenant_TenantId_Id", x => new { x.TenantId, x.Id });
                    table.CheckConstraint("CK_ConfiguracionesInboundTenant_AltaPorCif", "\"AltaPorCif\" IN ('ConAceptacion', 'Automatica')");
                    table.CheckConstraint("CK_ConfiguracionesInboundTenant_ModosCadena", "\"ModoDocumentoCaducado\" IN ('Apagada', 'SoloProponer', 'Activa') AND \"ModoContratoFinalizado\" IN ('Apagada', 'SoloProponer', 'Activa') AND \"ModoNuevaVersionInformacionCentro\" IN ('Apagada', 'SoloProponer', 'Activa') AND \"ModoAltaDeSujeto\" IN ('Apagada', 'SoloProponer', 'Activa') AND \"ModoAccidenteOParalizacion\" IN ('Apagada', 'SoloProponer', 'Activa') AND \"ModoPermisoDeTrabajoAbierto\" IN ('Apagada', 'SoloProponer', 'Activa') AND \"ModoCambioDeActividadOCentro\" IN ('Apagada', 'SoloProponer', 'Activa') AND \"ModoRequisitoQueBloqueaPagoIncumplido\" IN ('Apagada', 'SoloProponer', 'Activa') AND \"ModoSlaDeValidacionRoto\" IN ('Apagada', 'SoloProponer', 'Activa') AND \"ModoCierreDelDia\" IN ('Apagada', 'SoloProponer', 'Activa')");
                    table.CheckConstraint("CK_ConfiguracionesInboundTenant_VersionPositiva", "\"NumeroVersion\" >= 1");
                });

            migrationBuilder.CreateTable(
                name: "CambiosConfiguracionInbound",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ConfiguracionInboundTenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    VersionAnterior = table.Column<int>(type: "integer", nullable: false),
                    VersionNueva = table.Column<int>(type: "integer", nullable: false),
                    Ajuste = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    ValorAnterior = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    ValorNuevo = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    CambiadoPorUsuarioId = table.Column<Guid>(type: "uuid", nullable: false),
                    CambiadoEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CambiosConfiguracionInbound", x => x.Id);
                    table.CheckConstraint("CK_CambiosConfiguracionInbound_Ajuste", "\"Ajuste\" IN ('C-1', 'C-2', 'C-3', 'C-4', 'C-5', 'C-6', 'C-7', 'C-8', 'C-9', 'C-10', 'AltaPorCif')");
                    table.CheckConstraint("CK_CambiosConfiguracionInbound_CambiaElValor", "\"ValorAnterior\" <> \"ValorNuevo\"");
                    table.CheckConstraint("CK_CambiosConfiguracionInbound_ValoresDelAjuste", "CASE WHEN \"Ajuste\" = 'AltaPorCif' THEN \"ValorAnterior\" IN ('ConAceptacion', 'Automatica') AND \"ValorNuevo\" IN ('ConAceptacion', 'Automatica') ELSE \"ValorAnterior\" IN ('Apagada', 'SoloProponer', 'Activa') AND \"ValorNuevo\" IN ('Apagada', 'SoloProponer', 'Activa') END");
                    table.CheckConstraint("CK_CambiosConfiguracionInbound_VersionConsecutiva", "\"VersionAnterior\" >= 0 AND \"VersionNueva\" = \"VersionAnterior\" + 1");
                    table.ForeignKey(
                        name: "FK_CambiosConfiguracionInbound_ConfiguracionesInboundTenant_Te~",
                        columns: x => new { x.TenantId, x.ConfiguracionInboundTenantId },
                        principalTable: "ConfiguracionesInboundTenant",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_CambiosConfiguracionInbound_Configuracion_VersionNueva",
                table: "CambiosConfiguracionInbound",
                columns: new[] { "TenantId", "ConfiguracionInboundTenantId", "VersionNueva" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ConfiguracionesInboundTenant_TenantId",
                table: "ConfiguracionesInboundTenant",
                column: "TenantId",
                unique: true);

            // RLS con el patrón de PlantillasCredencial y HistorialVigenciaContratos. La configuración: el runtime la lee, da de
            // alta la del Tenant y cambia solo los ajustes y la versión (UPDATE por columna, también Version para la concurrencia
            // optimista); sin DELETE: se cambia, no se borra. El historial: solo se inserta, sin UPDATE ni DELETE. Soporte y
            // aprovisionamiento no tocan ninguna de las dos.
            migrationBuilder.Sql("""
                ALTER TABLE public."ConfiguracionesInboundTenant" ENABLE ROW LEVEL SECURITY;
                ALTER TABLE ONLY public."ConfiguracionesInboundTenant" FORCE ROW LEVEL SECURITY;
                CREATE POLICY aislamiento_tenant ON public."ConfiguracionesInboundTenant"
                    USING ("TenantId" = (SELECT public.app_ctx_tenant_id()))
                    WITH CHECK ("TenantId" = (SELECT public.app_ctx_tenant_id()));
                REVOKE ALL ON TABLE public."ConfiguracionesInboundTenant" FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
                GRANT SELECT, INSERT ON TABLE public."ConfiguracionesInboundTenant" TO cae_app_runtime;
                GRANT UPDATE ("ModoDocumentoCaducado", "ModoContratoFinalizado", "ModoNuevaVersionInformacionCentro", "ModoAltaDeSujeto",
                              "ModoAccidenteOParalizacion", "ModoPermisoDeTrabajoAbierto", "ModoCambioDeActividadOCentro",
                              "ModoRequisitoQueBloqueaPagoIncumplido", "ModoSlaDeValidacionRoto", "ModoCierreDelDia", "AltaPorCif",
                              "NumeroVersion", "Version")
                    ON TABLE public."ConfiguracionesInboundTenant" TO cae_app_runtime;

                ALTER TABLE public."CambiosConfiguracionInbound" ENABLE ROW LEVEL SECURITY;
                ALTER TABLE ONLY public."CambiosConfiguracionInbound" FORCE ROW LEVEL SECURITY;
                CREATE POLICY aislamiento_tenant ON public."CambiosConfiguracionInbound"
                    USING ("TenantId" = (SELECT public.app_ctx_tenant_id()))
                    WITH CHECK ("TenantId" = (SELECT public.app_ctx_tenant_id()));
                REVOKE ALL ON TABLE public."CambiosConfiguracionInbound" FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
                GRANT SELECT, INSERT ON TABLE public."CambiosConfiguracionInbound" TO cae_app_runtime;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "CambiosConfiguracionInbound");

            migrationBuilder.DropTable(
                name: "ConfiguracionesInboundTenant");
        }
    }
}
