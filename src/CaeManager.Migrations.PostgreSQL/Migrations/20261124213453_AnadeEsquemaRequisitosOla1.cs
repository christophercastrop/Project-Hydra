using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>
    /// Esquema aditivo de la ola 1 de requisitos Inbound, del Tenant TCE: IN-05 (nivel de origen y base normativa), IN-06
    /// (bloqueo de pago), B-16 («No aplica», <c>ExcepcionesRequisito</c>) e IN-07 (<c>EquivalenciasDocumentales</c>).
    /// <para>
    /// Nivel de origen de los requisitos que ya existen: se rellena con la regla de <c>RequisitoPlantilla.NivelDe</c> (legal o
    /// base N1, N1; convenio o base N2, N2; el resto, N3). Sin valor por defecto permanente: el 'N3' de la columna solo vive durante el
    /// relleno y se quita después, para que una escritura sin el nivel lo reciba del disparador con la misma regla (ver abajo)
    /// en vez de quedarse un legal como N3.
    /// </para>
    /// <para>
    /// «No aplica» nunca en N1 (Q-9), también en la base: el CHECK <c>CK_ExcepcionesRequisito_NuncaN1</c> lee la copia del nivel,
    /// y la FK compuesta con <c>ON UPDATE CASCADE</c> hacia (<c>TenantId</c>, <c>Id</c>, <c>NivelOrigen</c>) la mantiene: subir a N1
    /// un requisito con un «No aplica» propaga el nivel y el CHECK rechaza la edición. Las acciones de la FK corren como dueño
    /// de la tabla y sin RLS forzada, así que la propagación no depende de los privilegios del runtime.
    /// </para>
    /// <para>
    /// Compatible con la ranura anterior mientras drena: no conoce <c>NivelOrigen</c>, y el disparador
    /// <c>requisito_plantilla_nivel_origen_ranura_anterior</c> lo calcula en el INSERT que llega sin él, con el mismo CASE del
    /// relleno (<see cref="NivelSegunOrigenYBase"/>). Un valor explícito, el de la versión nueva, no se toca. Editar no lo
    /// necesita: la ranura anterior tampoco cambia la base al editar y el dominio no deja subir el origen por encima de ella, así
    /// que el nivel no cambia. Down revierte con pérdida: borra las dos tablas, las cuatro columnas y el disparador.
    /// </para>
    /// </summary>
    public partial class AnadeEsquemaRequisitosOla1 : Migration
    {
        // Mismo guardia que TraduceExtranjeroAModeloDeContratacion: sin un migrador que evite la RLS, el UPDATE no vería
        // ninguna fila y todos los requisitos quedarían en N3, también los legales.
        private const string GuardiaMigrador =
            """
            DO $$
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                    RAISE EXCEPTION 'AnadeEsquemaRequisitosOla1 necesita un migrador superusuario o con BYPASSRLS';
                END IF;
            END
            $$;
            """;

        /// <summary>
        /// La regla de <c>RequisitoPlantilla.NivelDe</c> en SQL, con una sola definición para el relleno y para el disparador de
        /// la ranura anterior: los dos la usan sobre el requisito <c>r</c> (su <c>Origen</c>) y su base <c>b</c> (su <c>Nivel</c>,
        /// NULL si no adopta ninguna).
        /// </summary>
        private const string NivelSegunOrigenYBase =
            """
            CASE
                WHEN r."Origen" = 'LegalN1' OR b."Nivel" = 'N1' THEN 'N1'
                WHEN r."Origen" = 'Convenio' OR b."Nivel" = 'N2' THEN 'N2'
                ELSE 'N3' END
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "BaseNormativa",
                table: "RequisitosPlantilla",
                type: "character varying(300)",
                maxLength: 300,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "BloqueaPago",
                table: "RequisitosPlantilla",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "NivelOrigen",
                table: "RequisitosPlantilla",
                type: "character varying(10)",
                maxLength: 10,
                nullable: false,
                defaultValue: "N3");

            migrationBuilder.AddColumn<string>(
                name: "ReferenciaNormativa",
                table: "RequisitosPlantilla",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.Sql(GuardiaMigrador);
            migrationBuilder.Sql($"""
                UPDATE public."RequisitosPlantilla" r
                SET "NivelOrigen" = {NivelSegunOrigenYBase}
                FROM public."RequisitosPlantilla" r2
                LEFT JOIN public."CatalogoRequisitosBase" b ON b."Id" = r2."RequisitoBaseId"
                WHERE r2."Id" = r."Id";
                ALTER TABLE public."RequisitosPlantilla" ALTER COLUMN "NivelOrigen" DROP DEFAULT;
                """);

            // shortcut: el disparador de NivelOrigen solo existe para la ranura anterior del relevo; lo retira una migración propia de la serie, detrás de la 8, que solo se fusiona cuando el despliegue de la ola 1 haya terminado en producción
            // La ranura anterior no conoce la columna y su INSERT llega con NULL (ya sin valor por defecto): el disparador lo
            // calcula con el mismo CASE del relleno, y un valor explícito, el de la versión nueva, no se toca. Corre como quien
            // inserta (sin SECURITY DEFINER): el runtime lee el catálogo base, que es global y sin RLS
            // (AnadeCatalogoBasePlataforma), así que ve el nivel de la base que adopta.
            migrationBuilder.Sql($"""
                CREATE FUNCTION public.requisito_plantilla_nivel_origen_ranura_anterior() RETURNS trigger
                LANGUAGE plpgsql
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
                BEGIN
                    IF NEW."NivelOrigen" IS NULL THEN
                        NEW."NivelOrigen" := (
                            SELECT {NivelSegunOrigenYBase}
                            FROM (SELECT NEW."Origen" AS "Origen", NEW."RequisitoBaseId" AS "RequisitoBaseId") r
                            LEFT JOIN public."CatalogoRequisitosBase" b ON b."Id" = r."RequisitoBaseId");
                    END IF;
                    RETURN NEW;
                END
                $$;
                REVOKE ALL ON FUNCTION public.requisito_plantilla_nivel_origen_ranura_anterior() FROM PUBLIC;

                CREATE TRIGGER requisito_plantilla_nivel_origen_ranura_anterior
                    BEFORE INSERT ON public."RequisitosPlantilla"
                    FOR EACH ROW EXECUTE FUNCTION public.requisito_plantilla_nivel_origen_ranura_anterior();
                """);

            migrationBuilder.AddUniqueConstraint(
                name: "AK_RequisitosPlantilla_TenantId_Id",
                table: "RequisitosPlantilla",
                columns: new[] { "TenantId", "Id" });

            migrationBuilder.CreateTable(
                name: "EquivalenciasDocumentales",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TipoDocumentoId = table.Column<Guid>(type: "uuid", nullable: false),
                    RequisitoId = table.Column<Guid>(type: "uuid", nullable: false),
                    Activa = table.Column<bool>(type: "boolean", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    Version = table.Column<Guid>(type: "uuid", nullable: false),
                    CreadoEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    EstaEliminado = table.Column<bool>(type: "boolean", nullable: false),
                    EliminadoEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    EliminadoPorUsuarioId = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_EquivalenciasDocumentales", x => x.Id);
                    table.ForeignKey(
                        name: "FK_EquivalenciasDocumentales_RequisitosPlantilla_TenantId_Requ~",
                        columns: x => new { x.TenantId, x.RequisitoId },
                        principalTable: "RequisitosPlantilla",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_EquivalenciasDocumentales_TiposDocumento_TenantId_TipoDocum~",
                        columns: x => new { x.TenantId, x.TipoDocumentoId },
                        principalTable: "TiposDocumento",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ExcepcionesRequisito",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ContratoAccesoId = table.Column<Guid>(type: "uuid", nullable: false),
                    RequisitoId = table.Column<Guid>(type: "uuid", nullable: false),
                    NivelOrigenRequisito = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    SujetoId = table.Column<Guid>(type: "uuid", nullable: true),
                    Motivo = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    AutorizadoPorNombre = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: false),
                    AutorizadoPorCargo = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: false),
                    DocumentoRespaldoId = table.Column<Guid>(type: "uuid", nullable: false),
                    MarcadoPorUsuarioId = table.Column<Guid>(type: "uuid", nullable: false),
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
                    table.PrimaryKey("PK_ExcepcionesRequisito", x => x.Id);
                    table.CheckConstraint("CK_ExcepcionesRequisito_NuncaN1", "\"NivelOrigenRequisito\" IN ('N2', 'N3')");
                    table.CheckConstraint("CK_ExcepcionesRequisito_TextosObligatorios", "btrim(\"Motivo\") <> '' AND btrim(\"AutorizadoPorNombre\") <> '' AND btrim(\"AutorizadoPorCargo\") <> ''");
                    table.CheckConstraint("CK_ExcepcionesRequisito_Vigencia", "\"VigenteHasta\" IS NULL OR \"VigenteHasta\" >= \"VigenteDesde\"");
                    table.ForeignKey(
                        name: "FK_ExcepcionesRequisito_ContratosAcceso_TenantId_ContratoAcces~",
                        columns: x => new { x.TenantId, x.ContratoAccesoId },
                        principalTable: "ContratosAcceso",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ExcepcionesRequisito_Documentos_TenantId_DocumentoRespaldoId",
                        columns: x => new { x.TenantId, x.DocumentoRespaldoId },
                        principalTable: "Documentos",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ExcepcionesRequisito_RequisitosPlantilla_TenantId_Requisito~",
                        columns: x => new { x.TenantId, x.RequisitoId },
                        principalTable: "RequisitosPlantilla",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.AddCheckConstraint(
                name: "CK_RequisitosPlantilla_NivelOrigen",
                table: "RequisitosPlantilla",
                sql: "\"NivelOrigen\" IN ('N1', 'N2', 'N3')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_RequisitosPlantilla_NivelSegunOrigen",
                table: "RequisitosPlantilla",
                sql: "(\"Origen\" <> 'LegalN1' OR \"NivelOrigen\" = 'N1') AND (\"Origen\" <> 'Convenio' OR \"NivelOrigen\" <> 'N3') AND (\"NivelOrigen\" = 'N3' OR \"Origen\" IN ('LegalN1', 'Convenio') OR \"RequisitoBaseId\" IS NOT NULL)");

            migrationBuilder.AddCheckConstraint(
                name: "CK_RequisitosPlantilla_ReferenciaConBase",
                table: "RequisitosPlantilla",
                sql: "\"ReferenciaNormativa\" IS NULL OR \"BaseNormativa\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_EquivalenciasDocumentales_TenantId_RequisitoId",
                table: "EquivalenciasDocumentales",
                columns: new[] { "TenantId", "RequisitoId" });

            migrationBuilder.CreateIndex(
                name: "IX_EquivalenciasDocumentales_TenantId_TipoDocumentoId_Requisit~",
                table: "EquivalenciasDocumentales",
                columns: new[] { "TenantId", "TipoDocumentoId", "RequisitoId" },
                unique: true,
                filter: "\"Activa\"");

            migrationBuilder.CreateIndex(
                name: "IX_ExcepcionesRequisito_TenantId_ContratoAccesoId_RequisitoId",
                table: "ExcepcionesRequisito",
                columns: new[] { "TenantId", "ContratoAccesoId", "RequisitoId" });

            migrationBuilder.CreateIndex(
                name: "IX_ExcepcionesRequisito_TenantId_DocumentoRespaldoId",
                table: "ExcepcionesRequisito",
                columns: new[] { "TenantId", "DocumentoRespaldoId" });

            migrationBuilder.CreateIndex(
                name: "IX_ExcepcionesRequisito_TenantId_RequisitoId",
                table: "ExcepcionesRequisito",
                columns: new[] { "TenantId", "RequisitoId" });

            // La FK que lleva el nivel del requisito a su «No aplica» (ver el resumen) y la RLS con el patrón de
            // PlantillasCredencial: el runtime lee, inserta y edita lo editable; sin DELETE (retirar es editar con fin hoy,
            // D-23, o desactivar la equivalencia). Soporte y aprovisionamiento no tocan ninguna de las dos.
            migrationBuilder.Sql("""
                ALTER TABLE public."RequisitosPlantilla"
                    ADD CONSTRAINT "AK_RequisitosPlantilla_TenantId_Id_NivelOrigen" UNIQUE ("TenantId", "Id", "NivelOrigen");
                ALTER TABLE public."ExcepcionesRequisito"
                    ADD CONSTRAINT "FK_ExcepcionesRequisito_RequisitosPlantilla_NivelOrigen"
                    FOREIGN KEY ("TenantId", "RequisitoId", "NivelOrigenRequisito")
                    REFERENCES public."RequisitosPlantilla" ("TenantId", "Id", "NivelOrigen")
                    ON UPDATE CASCADE ON DELETE RESTRICT;

                ALTER TABLE public."ExcepcionesRequisito" ENABLE ROW LEVEL SECURITY;
                ALTER TABLE ONLY public."ExcepcionesRequisito" FORCE ROW LEVEL SECURITY;
                CREATE POLICY aislamiento_tenant ON public."ExcepcionesRequisito"
                    USING ("TenantId" = (SELECT public.app_ctx_tenant_id()))
                    WITH CHECK ("TenantId" = (SELECT public.app_ctx_tenant_id()));
                REVOKE ALL ON TABLE public."ExcepcionesRequisito" FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
                GRANT SELECT, INSERT ON TABLE public."ExcepcionesRequisito" TO cae_app_runtime;
                GRANT UPDATE ("Motivo", "AutorizadoPorNombre", "AutorizadoPorCargo", "DocumentoRespaldoId", "VigenteDesde",
                              "VigenteHasta", "Version")
                    ON TABLE public."ExcepcionesRequisito" TO cae_app_runtime;

                ALTER TABLE public."EquivalenciasDocumentales" ENABLE ROW LEVEL SECURITY;
                ALTER TABLE ONLY public."EquivalenciasDocumentales" FORCE ROW LEVEL SECURITY;
                CREATE POLICY aislamiento_tenant ON public."EquivalenciasDocumentales"
                    USING ("TenantId" = (SELECT public.app_ctx_tenant_id()))
                    WITH CHECK ("TenantId" = (SELECT public.app_ctx_tenant_id()));
                REVOKE ALL ON TABLE public."EquivalenciasDocumentales" FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
                GRANT SELECT, INSERT ON TABLE public."EquivalenciasDocumentales" TO cae_app_runtime;
                GRANT UPDATE ("Activa", "Version") ON TABLE public."EquivalenciasDocumentales" TO cae_app_runtime;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Primero el disparador y su función, antes de la columna que rellenan.
            migrationBuilder.Sql("""
                DROP TRIGGER IF EXISTS requisito_plantilla_nivel_origen_ranura_anterior ON public."RequisitosPlantilla";
                DROP FUNCTION IF EXISTS public.requisito_plantilla_nivel_origen_ranura_anterior();
                """);

            migrationBuilder.DropTable(
                name: "EquivalenciasDocumentales");

            migrationBuilder.DropTable(
                name: "ExcepcionesRequisito");

            migrationBuilder.Sql("""
                ALTER TABLE public."RequisitosPlantilla" DROP CONSTRAINT IF EXISTS "AK_RequisitosPlantilla_TenantId_Id_NivelOrigen";
                """);

            migrationBuilder.DropUniqueConstraint(
                name: "AK_RequisitosPlantilla_TenantId_Id",
                table: "RequisitosPlantilla");

            migrationBuilder.DropCheckConstraint(
                name: "CK_RequisitosPlantilla_NivelOrigen",
                table: "RequisitosPlantilla");

            migrationBuilder.DropCheckConstraint(
                name: "CK_RequisitosPlantilla_NivelSegunOrigen",
                table: "RequisitosPlantilla");

            migrationBuilder.DropCheckConstraint(
                name: "CK_RequisitosPlantilla_ReferenciaConBase",
                table: "RequisitosPlantilla");

            migrationBuilder.DropColumn(
                name: "BaseNormativa",
                table: "RequisitosPlantilla");

            migrationBuilder.DropColumn(
                name: "BloqueaPago",
                table: "RequisitosPlantilla");

            migrationBuilder.DropColumn(
                name: "NivelOrigen",
                table: "RequisitosPlantilla");

            migrationBuilder.DropColumn(
                name: "ReferenciaNormativa",
                table: "RequisitosPlantilla");
        }
    }
}
