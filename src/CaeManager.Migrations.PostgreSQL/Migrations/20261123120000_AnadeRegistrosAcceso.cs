using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <inheritdoc />
    public partial class AnadeRegistrosAcceso : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddUniqueConstraint(
                name: "AK_CredencialesAcceso_TenantId_Id_TenantOrigenId_TrabajadorOri~",
                table: "CredencialesAcceso",
                columns: new[] { "TenantId", "Id", "TenantOrigenId", "TrabajadorOrigenId" });

            migrationBuilder.AddUniqueConstraint(
                name: "AK_ContratosAcceso_TenantId_Id_CentroId_EmpresaContratistaId",
                table: "ContratosAcceso",
                columns: new[] { "TenantId", "Id", "CentroId", "EmpresaContratistaId" });

            migrationBuilder.CreateTable(
                name: "RegistrosAcceso",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CentroId = table.Column<Guid>(type: "uuid", nullable: false),
                    ContratoAccesoId = table.Column<Guid>(type: "uuid", nullable: false),
                    EmpresaContratistaId = table.Column<Guid>(type: "uuid", nullable: false),
                    CredencialId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantOrigenId = table.Column<Guid>(type: "uuid", nullable: false),
                    TrabajadorOrigenId = table.Column<Guid>(type: "uuid", nullable: false),
                    SujetoNombre = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    Tipo = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    Medio = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    VeredictoAlRegistrar = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    OcurridoEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    RegistradoEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    RegistradoPorUsuarioId = table.Column<Guid>(type: "uuid", nullable: true),
                    PuntoDeAccesoId = table.Column<Guid>(type: "uuid", nullable: true),
                    ClaveIdempotencia = table.Column<Guid>(type: "uuid", nullable: false),
                    FechaDatosInstantaneaUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RegistrosAcceso", x => x.Id);
                    table.CheckConstraint("CK_RegistrosAcceso_MedioValido", "\"Medio\" IN ('PorteriaWeb', 'SinConexion', 'LectorTercero', 'Manual')");
                    table.CheckConstraint("CK_RegistrosAcceso_OrigenEnOtroTenant", "\"TenantOrigenId\" <> \"TenantId\"");
                    table.CheckConstraint("CK_RegistrosAcceso_QuienRegistraUnoSolo", "num_nonnulls(\"RegistradoPorUsuarioId\", \"PuntoDeAccesoId\") = 1");
                    table.CheckConstraint("CK_RegistrosAcceso_SinConexionConFechaDeDatos", "\"Medio\" <> 'SinConexion' OR \"FechaDatosInstantaneaUtc\" IS NOT NULL");
                    table.CheckConstraint("CK_RegistrosAcceso_TipoValido", "\"Tipo\" IN ('Entrada', 'Salida')");
                    table.CheckConstraint("CK_RegistrosAcceso_VeredictoValido", "\"VeredictoAlRegistrar\" IN ('Autorizado', 'AutorizadoEnTolerancia', 'NoAutorizado')");
                    table.ForeignKey(
                        name: "FK_RegistrosAcceso_Centros_TenantId_CentroId",
                        columns: x => new { x.TenantId, x.CentroId },
                        principalTable: "Centros",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_RegistrosAcceso_ContratosAcceso_TenantId_ContratoAccesoId_C~",
                        columns: x => new { x.TenantId, x.ContratoAccesoId, x.CentroId, x.EmpresaContratistaId },
                        principalTable: "ContratosAcceso",
                        principalColumns: new[] { "TenantId", "Id", "CentroId", "EmpresaContratistaId" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_RegistrosAcceso_CredencialesAcceso_TenantId_CredencialId_Te~",
                        columns: x => new { x.TenantId, x.CredencialId, x.TenantOrigenId, x.TrabajadorOrigenId },
                        principalTable: "CredencialesAcceso",
                        principalColumns: new[] { "TenantId", "Id", "TenantOrigenId", "TrabajadorOrigenId" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_RegistrosAcceso_Empresas_TenantId_EmpresaContratistaId",
                        columns: x => new { x.TenantId, x.EmpresaContratistaId },
                        principalTable: "Empresas",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_RegistrosAcceso_TenantId_CentroId_OcurridoEnUtc",
                table: "RegistrosAcceso",
                columns: new[] { "TenantId", "CentroId", "OcurridoEnUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_RegistrosAcceso_TenantId_ClaveIdempotencia",
                table: "RegistrosAcceso",
                columns: new[] { "TenantId", "ClaveIdempotencia" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_RegistrosAcceso_TenantId_ContratoAccesoId_CentroId_EmpresaC~",
                table: "RegistrosAcceso",
                columns: new[] { "TenantId", "ContratoAccesoId", "CentroId", "EmpresaContratistaId" });

            migrationBuilder.CreateIndex(
                name: "IX_RegistrosAcceso_TenantId_CredencialId_TenantOrigenId_Trabaj~",
                table: "RegistrosAcceso",
                columns: new[] { "TenantId", "CredencialId", "TenantOrigenId", "TrabajadorOrigenId" });

            migrationBuilder.CreateIndex(
                name: "IX_RegistrosAcceso_TenantId_EmpresaContratistaId",
                table: "RegistrosAcceso",
                columns: new[] { "TenantId", "EmpresaContratistaId" });

            // RLS con el patrón exacto de CredencialesAcceso y UsuariosControlAccesoCentro. El runtime solo lee e inserta:
            // la bitácora es de solo inserción y una corrección es otra fila. Soporte y aprovisionamiento no la tocan.
            //
            // El trigger rechaza UPDATE para todos (también para el propietario) y DELETE salvo a un superusuario, que es
            // la identidad de bootstrap con la que RetiradaTenantDemoService borra las filas del Tenant de demo; mismo
            // criterio de exención que app_proteger_es_participante_tec. Sin purga ni retención: el plazo está sin
            // decidir (D-11). Sin trigger de TRUNCATE: ningún rol de la aplicación tiene ese privilegio. Una supresión que
            // anonimice SujetoNombre, como prevé el plan, necesitará en su propia migración una excepción acotada a esa columna.
            migrationBuilder.Sql("""
                ALTER TABLE public."RegistrosAcceso" ENABLE ROW LEVEL SECURITY;
                ALTER TABLE ONLY public."RegistrosAcceso" FORCE ROW LEVEL SECURITY;
                CREATE POLICY aislamiento_tenant ON public."RegistrosAcceso"
                    USING ("TenantId" = (SELECT public.app_ctx_tenant_id()))
                    WITH CHECK ("TenantId" = (SELECT public.app_ctx_tenant_id()));
                REVOKE ALL ON TABLE public."RegistrosAcceso" FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
                GRANT SELECT, INSERT ON TABLE public."RegistrosAcceso" TO cae_app_runtime;

                CREATE FUNCTION public.registro_acceso_solo_insercion() RETURNS trigger
                LANGUAGE plpgsql
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
                BEGIN
                    IF TG_OP = 'DELETE' THEN
                        IF EXISTS (SELECT 1 FROM pg_catalog.pg_roles r WHERE r.rolname = current_user AND r.rolsuper) THEN
                            RETURN OLD;
                        END IF;
                        RAISE EXCEPTION 'RegistrosAcceso es de solo inserción: una fila no se borra' USING ERRCODE = '42501';
                    END IF;
                    RAISE EXCEPTION 'RegistrosAcceso es de solo inserción: una corrección es otra fila' USING ERRCODE = '42501';
                END
                $$;
                REVOKE ALL ON FUNCTION public.registro_acceso_solo_insercion() FROM PUBLIC;

                CREATE TRIGGER registro_acceso_solo_insercion
                    BEFORE UPDATE OR DELETE ON public."RegistrosAcceso"
                    FOR EACH ROW EXECUTE FUNCTION public.registro_acceso_solo_insercion();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "RegistrosAcceso");

            migrationBuilder.Sql("DROP FUNCTION IF EXISTS public.registro_acceso_solo_insercion();");

            migrationBuilder.DropUniqueConstraint(
                name: "AK_CredencialesAcceso_TenantId_Id_TenantOrigenId_TrabajadorOri~",
                table: "CredencialesAcceso");

            migrationBuilder.DropUniqueConstraint(
                name: "AK_ContratosAcceso_TenantId_Id_CentroId_EmpresaContratistaId",
                table: "ContratosAcceso");
        }
    }
}
