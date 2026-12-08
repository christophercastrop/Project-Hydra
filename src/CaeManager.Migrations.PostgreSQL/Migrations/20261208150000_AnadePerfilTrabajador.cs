using Microsoft.EntityFrameworkCore.Migrations;

namespace CaeManager.Migrations.PostgreSQL.Migrations;

public partial class AnadePerfilTrabajador : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "PerfilesTrabajador",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                TrabajadorId = table.Column<Guid>(type: "uuid", nullable: false),
                CodigoConvenio = table.Column<string>(type: "character varying(14)", maxLength: 14, nullable: false),
                CodigoPuesto = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                CodigosActividades = table.Column<string[]>(type: "text[]", nullable: false),
                CodigosRiesgos = table.Column<string[]>(type: "text[]", nullable: false),
                Version = table.Column<Guid>(type: "uuid", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_PerfilesTrabajador", x => x.Id);
                table.CheckConstraint("CK_PerfilesTrabajador_CodigoConvenio", "\"CodigoConvenio\" ~ '^[0-9]{14}$'");
                table.ForeignKey(
                    name: "FK_PerfilesTrabajador_Trabajadores_TenantId_TrabajadorId",
                    columns: x => new { x.TenantId, x.TrabajadorId },
                    principalTable: "Trabajadores",
                    principalColumns: ["TenantId", "Id"],
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateIndex(
            name: "IX_PerfilesTrabajador_TenantId_TrabajadorId",
            table: "PerfilesTrabajador",
            columns: ["TenantId", "TrabajadorId"],
            unique: true);

        // El GRANT DELETE se usa solo para la purga de Retención.
        migrationBuilder.Sql("""
            ALTER TABLE public."PerfilesTrabajador" ENABLE ROW LEVEL SECURITY;
            ALTER TABLE ONLY public."PerfilesTrabajador" FORCE ROW LEVEL SECURITY;
            CREATE POLICY aislamiento_tenant ON public."PerfilesTrabajador"
                USING ("TenantId" = (SELECT public.app_ctx_tenant_id()))
                WITH CHECK ("TenantId" = (SELECT public.app_ctx_tenant_id()));
            REVOKE ALL ON TABLE public."PerfilesTrabajador" FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
            GRANT SELECT, INSERT ON TABLE public."PerfilesTrabajador" TO cae_app_runtime;
            GRANT DELETE ON TABLE public."PerfilesTrabajador" TO cae_app_runtime;
            GRANT SELECT ON TABLE public."PerfilesTrabajador" TO cae_app_soporte;
            GRANT UPDATE ("CodigoConvenio", "CodigoPuesto", "CodigosActividades", "CodigosRiesgos", "Version")
                ON TABLE public."PerfilesTrabajador" TO cae_app_runtime;
            """);

        // FOR SHARE espera a una anonimización en curso y hace que la purga espere a una declaración en curso.
        migrationBuilder.Sql("""
            CREATE FUNCTION public.perfil_trabajador_impide_declaracion_tras_anonimizacion() RETURNS trigger
                LANGUAGE plpgsql
                SECURITY INVOKER
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
            DECLARE
                v_anonimizado boolean;
            BEGIN
                SELECT t."AnonimizadoEnUtc" IS NOT NULL INTO v_anonimizado
                  FROM public."Trabajadores" t
                 WHERE t."TenantId" = NEW."TenantId" AND t."Id" = NEW."TrabajadorId"
                   FOR SHARE;

                IF v_anonimizado THEN
                    RAISE EXCEPTION 'No se puede declarar el perfil de un Trabajador anonimizado.'
                        USING ERRCODE = 'check_violation', CONSTRAINT = 'TR_PerfilesTrabajador_TrabajadorNoAnonimizado';
                END IF;

                RETURN NEW;
            END;
            $$;

            CREATE TRIGGER "TR_PerfilesTrabajador_TrabajadorNoAnonimizado"
                BEFORE INSERT OR UPDATE ON public."PerfilesTrabajador"
                FOR EACH ROW EXECUTE FUNCTION public.perfil_trabajador_impide_declaracion_tras_anonimizacion();
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DROP TRIGGER "TR_PerfilesTrabajador_TrabajadorNoAnonimizado" ON public."PerfilesTrabajador";
            DROP FUNCTION public.perfil_trabajador_impide_declaracion_tras_anonimizacion();
            """);
        migrationBuilder.DropTable(name: "PerfilesTrabajador");
    }
}
