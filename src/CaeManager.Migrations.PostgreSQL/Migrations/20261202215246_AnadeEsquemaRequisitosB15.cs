using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>
    /// Esquema aditivo de B-15 (capas del contrato de acceso), del Tenant TCE, que desbloquea la resolución por capas de
    /// B-15b: <c>ActividadesContrato</c> (Q-5), <c>RiesgosContrato</c> (CA-4, solo cuentan los validados),
    /// <c>AjustesRequisitoContrato</c> (capa 5: modificar o incluir un requisito en un contrato; excluir es
    /// <c>ExcepcionesRequisito</c>) y el país de la Empresa contratista en <c>ContratosAcceso</c> (decisión del 2026-11-14).
    /// <para>
    /// Las tres tablas siguen el patrón de <c>AnadeEsquemaRequisitosOla1</c>: RLS forzada con <c>aislamiento_tenant</c>, FK
    /// compuestas con <c>TenantId</c> hacia el contrato, el requisito y el tipo de documento, FK simple hacia el catálogo base
    /// global, CHECK que repiten los enums y las invariantes del dominio, y sin DELETE para el runtime. Además, en SQL, lo que
    /// EF no modela: la FK del nivel del requisito con <c>ON UPDATE CASCADE</c> (como la del «No aplica», sin ningún CHECK
    /// sobre N1: esa regla la decide B-15b) y dos restricciones de exclusión sobre el periodo inclusivo
    /// <c>[VigenteDesde, VigenteHasta]</c>, que dejan un solo ajuste vigente cada día por contrato y requisito, o por contrato
    /// y tipo de documento. Usan <c>btree_gist</c>, que crea la línea base.
    /// </para>
    /// <para>
    /// Compatible con la ranura anterior mientras drena: no conoce las tablas, y la columna nueva del contrato es nullable y
    /// sin valor por defecto (nulo = país desconocido), así que sus altas y ediciones no la tocan. No rellena datos. Down
    /// revierte con pérdida: borra las tres tablas y la columna.
    /// </para>
    /// </summary>
    public partial class AnadeEsquemaRequisitosB15 : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "PaisEmpresaContratista",
                table: "ContratosAcceso",
                type: "character varying(2)",
                maxLength: 2,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ActividadesContrato",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ContratoAccesoId = table.Column<Guid>(type: "uuid", nullable: false),
                    ActividadId = table.Column<Guid>(type: "uuid", nullable: false),
                    AnadidaPorUsuarioId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    Version = table.Column<Guid>(type: "uuid", nullable: false),
                    CreadoEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    EstaEliminado = table.Column<bool>(type: "boolean", nullable: false),
                    EliminadoEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    EliminadoPorUsuarioId = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ActividadesContrato", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ActividadesContrato_CatalogoActividades_ActividadId",
                        column: x => x.ActividadId,
                        principalTable: "CatalogoActividades",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ActividadesContrato_ContratosAcceso_TenantId_ContratoAcceso~",
                        columns: x => new { x.TenantId, x.ContratoAccesoId },
                        principalTable: "ContratosAcceso",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "AjustesRequisitoContrato",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ContratoAccesoId = table.Column<Guid>(type: "uuid", nullable: false),
                    Clase = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    RequisitoId = table.Column<Guid>(type: "uuid", nullable: true),
                    TipoDocumentoId = table.Column<Guid>(type: "uuid", nullable: true),
                    Entidad = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: true),
                    NivelOrigenRequisito = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    ModoVigencia = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: true),
                    VigenciaMeses = table.Column<int>(type: "integer", nullable: true),
                    ToleranciaDias = table.Column<int>(type: "integer", nullable: true),
                    BloqueaAcceso = table.Column<bool>(type: "boolean", nullable: true),
                    TiposContratacion = table.Column<int>(type: "integer", nullable: true),
                    Motivo = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    AutorUsuarioId = table.Column<Guid>(type: "uuid", nullable: false),
                    VigenteDesde = table.Column<DateOnly>(type: "date", nullable: false),
                    VigenteHasta = table.Column<DateOnly>(type: "date", nullable: true),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    Version = table.Column<Guid>(type: "uuid", nullable: false),
                    CreadoEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    EstaEliminado = table.Column<bool>(type: "boolean", nullable: false),
                    EliminadoEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    EliminadoPorUsuarioId = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AjustesRequisitoContrato", x => x.Id);
                    table.CheckConstraint("CK_AjustesRequisitoContrato_Clase", "\"Clase\" IN ('Modificar', 'Incluir')");
                    table.CheckConstraint("CK_AjustesRequisitoContrato_ColumnasSegunClase", "(\"Clase\" = 'Modificar') = (\"RequisitoId\" IS NOT NULL) AND (\"Clase\" = 'Incluir') = (\"TipoDocumentoId\" IS NOT NULL) AND (\"Clase\" = 'Incluir') = (\"Entidad\" IS NOT NULL) AND (\"Clase\" = 'Incluir') = (\"TiposContratacion\" IS NOT NULL)");
                    table.CheckConstraint("CK_AjustesRequisitoContrato_Entidad", "\"Entidad\" IN ('Empresa', 'Trabajador', 'VehiculoOMaquina')");
                    table.CheckConstraint("CK_AjustesRequisitoContrato_InclusionCompletaN3", "\"Clase\" <> 'Incluir' OR (\"ModoVigencia\" IS NOT NULL AND \"BloqueaAcceso\" IS NOT NULL AND \"NivelOrigenRequisito\" = 'N3')");
                    table.CheckConstraint("CK_AjustesRequisitoContrato_ModificaAlgo", "\"Clase\" <> 'Modificar' OR \"ModoVigencia\" IS NOT NULL OR \"ToleranciaDias\" IS NOT NULL OR \"BloqueaAcceso\" IS NOT NULL");
                    table.CheckConstraint("CK_AjustesRequisitoContrato_ModoVigencia", "\"ModoVigencia\" IN ('Fija', 'LaPoneElDocumento', 'SinVencimiento')");
                    table.CheckConstraint("CK_AjustesRequisitoContrato_Motivo", "btrim(\"Motivo\") <> ''");
                    table.CheckConstraint("CK_AjustesRequisitoContrato_NivelOrigen", "\"NivelOrigenRequisito\" IN ('N1', 'N2', 'N3')");
                    table.CheckConstraint("CK_AjustesRequisitoContrato_TiposContratacion", "\"TiposContratacion\" IS NULL OR (\"TiposContratacion\" > 0 AND (\"TiposContratacion\" & ~15) = 0 AND (\"Entidad\" = 'Trabajador' OR \"TiposContratacion\" = 15))");
                    table.CheckConstraint("CK_AjustesRequisitoContrato_Tolerancia", "\"ToleranciaDias\" IS NULL OR (\"ToleranciaDias\" BETWEEN 0 AND 365 AND \"ModoVigencia\" IS DISTINCT FROM 'SinVencimiento' AND (\"Clase\" = 'Modificar' OR \"ToleranciaDias\" >= 1))");
                    table.CheckConstraint("CK_AjustesRequisitoContrato_Vigencia", "\"VigenteHasta\" IS NULL OR \"VigenteHasta\" >= \"VigenteDesde\"");
                    table.CheckConstraint("CK_AjustesRequisitoContrato_VigenciaSiFija", "(\"ModoVigencia\" IS DISTINCT FROM 'Fija' OR \"VigenciaMeses\" IS NOT NULL) AND (\"VigenciaMeses\" IS NULL OR (\"ModoVigencia\" IS NOT DISTINCT FROM 'Fija' AND \"VigenciaMeses\" BETWEEN 1 AND 120))");
                    table.ForeignKey(
                        name: "FK_AjustesRequisitoContrato_ContratosAcceso_TenantId_ContratoA~",
                        columns: x => new { x.TenantId, x.ContratoAccesoId },
                        principalTable: "ContratosAcceso",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_AjustesRequisitoContrato_RequisitosPlantilla_TenantId_Requi~",
                        columns: x => new { x.TenantId, x.RequisitoId },
                        principalTable: "RequisitosPlantilla",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_AjustesRequisitoContrato_TiposDocumento_TenantId_TipoDocume~",
                        columns: x => new { x.TenantId, x.TipoDocumentoId },
                        principalTable: "TiposDocumento",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "RiesgosContrato",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ContratoAccesoId = table.Column<Guid>(type: "uuid", nullable: false),
                    RiesgoId = table.Column<Guid>(type: "uuid", nullable: false),
                    DescripcionOtro = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    Validado = table.Column<bool>(type: "boolean", nullable: false),
                    ValidadoPorUsuarioId = table.Column<Guid>(type: "uuid", nullable: true),
                    ValidadoEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Descartado = table.Column<bool>(type: "boolean", nullable: false),
                    DescartadoPorUsuarioId = table.Column<Guid>(type: "uuid", nullable: true),
                    DescartadoEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    PropuestoPorUsuarioId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    Version = table.Column<Guid>(type: "uuid", nullable: false),
                    CreadoEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    EstaEliminado = table.Column<bool>(type: "boolean", nullable: false),
                    EliminadoEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    EliminadoPorUsuarioId = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RiesgosContrato", x => x.Id);
                    table.CheckConstraint("CK_RiesgosContrato_DescarteCompleto", "\"Descartado\" = (\"DescartadoPorUsuarioId\" IS NOT NULL) AND \"Descartado\" = (\"DescartadoEnUtc\" IS NOT NULL)");
                    table.CheckConstraint("CK_RiesgosContrato_DescripcionOtro", "\"DescripcionOtro\" IS NULL OR btrim(\"DescripcionOtro\") <> ''");
                    table.CheckConstraint("CK_RiesgosContrato_UnaDecision", "NOT (\"Validado\" AND \"Descartado\")");
                    table.CheckConstraint("CK_RiesgosContrato_ValidacionCompleta", "\"Validado\" = (\"ValidadoPorUsuarioId\" IS NOT NULL) AND \"Validado\" = (\"ValidadoEnUtc\" IS NOT NULL)");
                    table.ForeignKey(
                        name: "FK_RiesgosContrato_CatalogoRiesgos_RiesgoId",
                        column: x => x.RiesgoId,
                        principalTable: "CatalogoRiesgos",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_RiesgosContrato_ContratosAcceso_TenantId_ContratoAccesoId",
                        columns: x => new { x.TenantId, x.ContratoAccesoId },
                        principalTable: "ContratosAcceso",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.AddCheckConstraint(
                name: "CK_ContratosAcceso_PaisEmpresaContratista",
                table: "ContratosAcceso",
                sql: "\"PaisEmpresaContratista\" IS NULL OR \"PaisEmpresaContratista\" ~ '^[A-Z]{2}$'");

            migrationBuilder.CreateIndex(
                name: "IX_ActividadesContrato_ActividadId",
                table: "ActividadesContrato",
                column: "ActividadId");

            migrationBuilder.CreateIndex(
                name: "IX_ActividadesContrato_TenantId_ContratoAccesoId_ActividadId",
                table: "ActividadesContrato",
                columns: new[] { "TenantId", "ContratoAccesoId", "ActividadId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AjustesRequisitoContrato_TenantId_ContratoAccesoId_Requisit~",
                table: "AjustesRequisitoContrato",
                columns: new[] { "TenantId", "ContratoAccesoId", "RequisitoId" });

            migrationBuilder.CreateIndex(
                name: "IX_AjustesRequisitoContrato_TenantId_ContratoAccesoId_TipoDocu~",
                table: "AjustesRequisitoContrato",
                columns: new[] { "TenantId", "ContratoAccesoId", "TipoDocumentoId" });

            migrationBuilder.CreateIndex(
                name: "IX_AjustesRequisitoContrato_TenantId_RequisitoId",
                table: "AjustesRequisitoContrato",
                columns: new[] { "TenantId", "RequisitoId" });

            migrationBuilder.CreateIndex(
                name: "IX_AjustesRequisitoContrato_TenantId_TipoDocumentoId",
                table: "AjustesRequisitoContrato",
                columns: new[] { "TenantId", "TipoDocumentoId" });

            migrationBuilder.CreateIndex(
                name: "IX_RiesgosContrato_RiesgoId",
                table: "RiesgosContrato",
                column: "RiesgoId");

            migrationBuilder.CreateIndex(
                name: "IX_RiesgosContrato_TenantId_ContratoAccesoId_RiesgoId",
                table: "RiesgosContrato",
                columns: new[] { "TenantId", "ContratoAccesoId", "RiesgoId" },
                unique: true,
                filter: "\"DescripcionOtro\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_RiesgosContrato_TenantId_ContratoAccesoId_RiesgoId_Descripc~",
                table: "RiesgosContrato",
                columns: new[] { "TenantId", "ContratoAccesoId", "RiesgoId", "DescripcionOtro" },
                unique: true,
                filter: "\"DescripcionOtro\" IS NOT NULL");

            // Lo que EF no modela (ver el resumen) y la RLS con el patrón de la ola 1: el runtime lee, inserta y edita solo lo
            // editable; sin DELETE (retirar un ajuste es editar con fin hoy, D-23; un riesgo se descarta, no se borra; quitar
            // una Actividad del contrato no está fijado). Soporte y aprovisionamiento no tocan ninguna de las tres.
            migrationBuilder.Sql("""
                ALTER TABLE public."AjustesRequisitoContrato"
                    ADD CONSTRAINT "FK_AjustesRequisitoContrato_RequisitosPlantilla_NivelOrigen"
                    FOREIGN KEY ("TenantId", "RequisitoId", "NivelOrigenRequisito")
                    REFERENCES public."RequisitosPlantilla" ("TenantId", "Id", "NivelOrigen")
                    ON UPDATE CASCADE ON DELETE RESTRICT;
                ALTER TABLE public."AjustesRequisitoContrato"
                    ADD CONSTRAINT "EX_AjustesRequisitoContrato_UnaModificacionVigente"
                    EXCLUDE USING gist ("TenantId" WITH =, "ContratoAccesoId" WITH =, "RequisitoId" WITH =,
                                        daterange("VigenteDesde", "VigenteHasta", '[]') WITH &&)
                    WHERE ("Clase" = 'Modificar');
                ALTER TABLE public."AjustesRequisitoContrato"
                    ADD CONSTRAINT "EX_AjustesRequisitoContrato_UnaInclusionVigente"
                    EXCLUDE USING gist ("TenantId" WITH =, "ContratoAccesoId" WITH =, "TipoDocumentoId" WITH =,
                                        daterange("VigenteDesde", "VigenteHasta", '[]') WITH &&)
                    WHERE ("Clase" = 'Incluir');

                ALTER TABLE public."ActividadesContrato" ENABLE ROW LEVEL SECURITY;
                ALTER TABLE ONLY public."ActividadesContrato" FORCE ROW LEVEL SECURITY;
                CREATE POLICY aislamiento_tenant ON public."ActividadesContrato"
                    USING ("TenantId" = (SELECT public.app_ctx_tenant_id()))
                    WITH CHECK ("TenantId" = (SELECT public.app_ctx_tenant_id()));
                REVOKE ALL ON TABLE public."ActividadesContrato" FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
                GRANT SELECT, INSERT ON TABLE public."ActividadesContrato" TO cae_app_runtime;

                ALTER TABLE public."RiesgosContrato" ENABLE ROW LEVEL SECURITY;
                ALTER TABLE ONLY public."RiesgosContrato" FORCE ROW LEVEL SECURITY;
                CREATE POLICY aislamiento_tenant ON public."RiesgosContrato"
                    USING ("TenantId" = (SELECT public.app_ctx_tenant_id()))
                    WITH CHECK ("TenantId" = (SELECT public.app_ctx_tenant_id()));
                REVOKE ALL ON TABLE public."RiesgosContrato" FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
                GRANT SELECT, INSERT ON TABLE public."RiesgosContrato" TO cae_app_runtime;
                GRANT UPDATE ("Validado", "ValidadoPorUsuarioId", "ValidadoEnUtc", "Descartado", "DescartadoPorUsuarioId",
                              "DescartadoEnUtc", "Version")
                    ON TABLE public."RiesgosContrato" TO cae_app_runtime;

                ALTER TABLE public."AjustesRequisitoContrato" ENABLE ROW LEVEL SECURITY;
                ALTER TABLE ONLY public."AjustesRequisitoContrato" FORCE ROW LEVEL SECURITY;
                CREATE POLICY aislamiento_tenant ON public."AjustesRequisitoContrato"
                    USING ("TenantId" = (SELECT public.app_ctx_tenant_id()))
                    WITH CHECK ("TenantId" = (SELECT public.app_ctx_tenant_id()));
                REVOKE ALL ON TABLE public."AjustesRequisitoContrato" FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
                GRANT SELECT, INSERT ON TABLE public."AjustesRequisitoContrato" TO cae_app_runtime;
                GRANT UPDATE ("ModoVigencia", "VigenciaMeses", "ToleranciaDias", "BloqueaAcceso", "TiposContratacion", "Motivo",
                              "VigenteDesde", "VigenteHasta", "Version")
                    ON TABLE public."AjustesRequisitoContrato" TO cae_app_runtime;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ActividadesContrato");

            migrationBuilder.DropTable(
                name: "AjustesRequisitoContrato");

            migrationBuilder.DropTable(
                name: "RiesgosContrato");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ContratosAcceso_PaisEmpresaContratista",
                table: "ContratosAcceso");

            migrationBuilder.DropColumn(
                name: "PaisEmpresaContratista",
                table: "ContratosAcceso");
        }
    }
}
