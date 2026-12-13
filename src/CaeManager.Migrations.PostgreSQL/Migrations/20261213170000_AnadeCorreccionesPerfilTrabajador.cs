using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>IN-43.1. Solo esquema. La lectura del Perfil del Trabajador sigue cerrada.</summary>
    public partial class AnadeCorreccionesPerfilTrabajador : Migration
    {
        private const string ReferenciasAnteriores =
            """
            ("Tipo" = 'PorActividad') = ("ActividadId" IS NOT NULL) AND ("Tipo" = 'PorRiesgo') = ("RiesgoId" IS NOT NULL) AND ("Tipo" = 'DeCentro') = ("CentroId" IS NOT NULL) AND ("Tipo" = 'ExigenciasClienteEmpresarial') = ("ClienteEmpresarialId" IS NOT NULL)
            """;

        private static void ReferenciasPlantilla(MigrationBuilder migrationBuilder, bool conPuesto)
        {
            migrationBuilder.DropCheckConstraint("CK_PlantillasRequisitos_Tipo", "PlantillasRequisitos");
            migrationBuilder.DropCheckConstraint("CK_PlantillasRequisitos_UnaReferenciaSegunTipo", "PlantillasRequisitos");
            migrationBuilder.AddCheckConstraint("CK_PlantillasRequisitos_Tipo", "PlantillasRequisitos",
                "\"Tipo\" IN ('PorActividad', 'PorRiesgo', 'DeCentro', 'ExigenciasClienteEmpresarial'" + (conPuesto ? ", 'PorPuesto')" : ")"));
            migrationBuilder.AddCheckConstraint("CK_PlantillasRequisitos_UnaReferenciaSegunTipo", "PlantillasRequisitos",
                (conPuesto ? "(\"Tipo\" = 'PorPuesto') = (\"PuestoId\" IS NOT NULL) AND " : "") + ReferenciasAnteriores);
        }

        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Si otra transacción retiene PlantillasRequisitos, falla pronto en vez de bloquear a la versión en marcha.
            migrationBuilder.Sql("SET LOCAL lock_timeout = '5s';");
            migrationBuilder.AddColumn<Guid>("PuestoId", "PlantillasRequisitos", type: "uuid", nullable: true);
            ReferenciasPlantilla(migrationBuilder, conPuesto: true);
            migrationBuilder.CreateIndex("IX_PlantillasRequisitos_PuestoId", "PlantillasRequisitos", "PuestoId");
            migrationBuilder.CreateIndex("IX_PlantillasRequisitos_TenantId_PuestoId", "PlantillasRequisitos",
                new[] { "TenantId", "PuestoId" }, unique: true, filter: "\"PuestoId\" IS NOT NULL AND \"Activa\"");
            migrationBuilder.AddForeignKey("FK_PlantillasRequisitos_CatalogoPuestos_PuestoId", "PlantillasRequisitos",
                "PuestoId", "CatalogoPuestos", principalColumn: "Id", onDelete: ReferentialAction.Restrict);

            migrationBuilder.CreateTable(
                name: "CorreccionesPerfilTrabajador",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ContratoAccesoId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantOrigenId = table.Column<Guid>(type: "uuid", nullable: false),
                    TrabajadorOrigenId = table.Column<Guid>(type: "uuid", nullable: false),
                    Revision = table.Column<int>(type: "integer", nullable: false),
                    VigenteDesde = table.Column<DateOnly>(type: "date", nullable: false),
                    PuestoId = table.Column<Guid>(type: "uuid", nullable: false),
                    ActividadIds = table.Column<Guid[]>(type: "uuid[]", nullable: false),
                    RiesgoIds = table.Column<Guid[]>(type: "uuid[]", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CorreccionesPerfilTrabajador", x => x.Id);
                    table.CheckConstraint("CK_CorreccionesPerfilTrabajador_TecAjeno", "\"TenantOrigenId\" <> \"TenantId\"");
                    table.CheckConstraint("CK_CorreccionesPerfilTrabajador_Revision", "\"Revision\" > 0");
                    table.ForeignKey("FK_CorreccionesPerfilTrabajador_Contrato",
                        x => new { x.TenantId, x.ContratoAccesoId }, "ContratosAcceso",
                        principalColumns: new[] { "TenantId", "Id" }, onDelete: ReferentialAction.Cascade);
                    table.ForeignKey("FK_CorreccionesPerfilTrabajador_CatalogoPuestos_PuestoId",
                        x => x.PuestoId, "CatalogoPuestos", principalColumn: "Id", onDelete: ReferentialAction.Restrict);
                });
            migrationBuilder.CreateIndex("IX_CorreccionesPerfilTrabajador_PuestoId", "CorreccionesPerfilTrabajador", "PuestoId");
            migrationBuilder.CreateIndex("UX_CorreccionesPerfilTrabajador_Revision", "CorreccionesPerfilTrabajador",
                new[] { "TenantId", "ContratoAccesoId", "TenantOrigenId", "TrabajadorOrigenId", "Revision" }, unique: true);

            migrationBuilder.Sql("""
                ALTER TABLE public."CorreccionesPerfilTrabajador" ENABLE ROW LEVEL SECURITY;
                ALTER TABLE ONLY public."CorreccionesPerfilTrabajador" FORCE ROW LEVEL SECURITY;
                CREATE POLICY aislamiento_tenant ON public."CorreccionesPerfilTrabajador"
                    USING ("TenantId" = (SELECT public.app_ctx_tenant_id()))
                    WITH CHECK ("TenantId" = (SELECT public.app_ctx_tenant_id()));
                REVOKE ALL ON TABLE public."CorreccionesPerfilTrabajador"
                    FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
                GRANT SELECT, INSERT ON TABLE public."CorreccionesPerfilTrabajador" TO cae_app_runtime;

                CREATE FUNCTION public.correccion_perfil_trabajador_solo_anade() RETURNS trigger
                    LANGUAGE plpgsql SECURITY INVOKER
                    SET search_path TO 'pg_catalog', 'pg_temp'
                    AS $$
                DECLARE
                    v_hoy date := (pg_catalog.clock_timestamp() AT TIME ZONE 'Europe/Madrid')::date;
                    v_ultima integer;
                BEGIN
                    IF TG_OP = 'UPDATE' THEN
                        RAISE EXCEPTION 'Una revisión de la corrección no se modifica.'
                            USING ERRCODE = 'check_violation', CONSTRAINT = 'TR_CorreccionesPerfilTrabajador_Inmutable';
                    END IF;

                    IF NOT COALESCE(public.app_ctx_valido(), false)
                       OR public.app_ctx_tenant_id() IS DISTINCT FROM NEW."TenantId"
                       OR public.app_ctx_usuario_id() IS NULL THEN
                        RAISE EXCEPTION 'Se requiere el contexto firmado del Tenant TCE.' USING ERRCODE = '42501';
                    END IF;

                    IF NOT EXISTS (
                        SELECT 1 FROM public.app_inbound_tce_asignaciones_confirmadas(
                            NEW."TenantOrigenId", NULL, NEW."TrabajadorOrigenId") a
                        WHERE a."ContratoAccesoId" = NEW."ContratoAccesoId"
                          AND a."TrabajadorId" = NEW."TrabajadorOrigenId"
                    ) THEN
                        RAISE EXCEPTION 'La corrección requiere una asignación confirmada en el contrato.'
                            USING ERRCODE = 'foreign_key_violation', CONSTRAINT = 'TR_CorreccionesPerfilTrabajador_Asignacion';
                    END IF;

                    -- La comparación con el catálogo rechaza también duplicados, nulos y referencias inexistentes.
                    IF NEW."ActividadIds" IS DISTINCT FROM ARRAY(
                            SELECT "Id" FROM public."CatalogoActividades" WHERE "Id" = ANY(NEW."ActividadIds") ORDER BY "Id")
                       OR NEW."RiesgoIds" IS DISTINCT FROM ARRAY(
                            SELECT "Id" FROM public."CatalogoRiesgos" WHERE "Id" = ANY(NEW."RiesgoIds") ORDER BY "Id") THEN
                        RAISE EXCEPTION 'Referencias de catálogo no válidas.'
                            USING ERRCODE = 'check_violation', CONSTRAINT = 'TR_CorreccionesPerfilTrabajador_Catalogo';
                    END IF;

                    -- Dos escritores que parten de la misma revisión compiten por la misma clave única.
                    SELECT COALESCE(max(c."Revision"), 0) INTO v_ultima
                      FROM public."CorreccionesPerfilTrabajador" c
                     WHERE c."TenantId" = NEW."TenantId" AND c."ContratoAccesoId" = NEW."ContratoAccesoId"
                       AND c."TenantOrigenId" = NEW."TenantOrigenId" AND c."TrabajadorOrigenId" = NEW."TrabajadorOrigenId";
                    IF NEW."Revision" <> v_ultima + 1
                       OR NEW."VigenteDesde" <> v_hoy + (CASE WHEN v_ultima = 0 THEN 0 ELSE 1 END) THEN
                        RAISE EXCEPTION 'La primera corrección comienza hoy y cada cambio comienza mañana.'
                            USING ERRCODE = 'check_violation', CONSTRAINT = 'TR_CorreccionesPerfilTrabajador_Vigencia';
                    END IF;
                    RETURN NEW;
                END;
                $$;
                REVOKE ALL ON FUNCTION public.correccion_perfil_trabajador_solo_anade()
                    FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
                CREATE TRIGGER "TR_CorreccionesPerfilTrabajador_SoloAnade"
                    BEFORE INSERT OR UPDATE ON public."CorreccionesPerfilTrabajador"
                    FOR EACH ROW EXECUTE FUNCTION public.correccion_perfil_trabajador_solo_anade();
                """);
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // El CHECK anterior se valida sobre todas las filas, incluso las retiradas. Si hay un puesto, aborta.
            ReferenciasPlantilla(migrationBuilder, conPuesto: false);
            migrationBuilder.Sql("""
                DO $aislamiento$
                BEGIN
                    IF pg_catalog.current_setting('transaction_isolation') <> 'read committed' THEN
                        RAISE EXCEPTION 'La reversión requiere READ COMMITTED.' USING ERRCODE = '25000';
                    END IF;
                END
                $aislamiento$;
                LOCK TABLE public."CorreccionesPerfilTrabajador" IN ACCESS EXCLUSIVE MODE;
                ALTER TABLE ONLY public."CorreccionesPerfilTrabajador" NO FORCE ROW LEVEL SECURITY;
                DO $migracion$
                BEGIN
                    IF pg_catalog.row_security_active('public."CorreccionesPerfilTrabajador"'::regclass) THEN
                        RAISE EXCEPTION 'El migrador debe ver todos los Tenants propietarios.' USING ERRCODE = '42501';
                    END IF;
                    IF EXISTS (SELECT 1 FROM public."CorreccionesPerfilTrabajador") THEN
                        RAISE EXCEPTION 'No se pueden descartar las correcciones del Perfil del Trabajador.';
                    END IF;
                END
                $migracion$;
                DROP TRIGGER "TR_CorreccionesPerfilTrabajador_SoloAnade" ON public."CorreccionesPerfilTrabajador";
                DROP FUNCTION public.correccion_perfil_trabajador_solo_anade();
                """);
            migrationBuilder.DropTable("CorreccionesPerfilTrabajador");
            migrationBuilder.DropForeignKey("FK_PlantillasRequisitos_CatalogoPuestos_PuestoId", "PlantillasRequisitos");
            migrationBuilder.DropIndex("IX_PlantillasRequisitos_TenantId_PuestoId", "PlantillasRequisitos");
            migrationBuilder.DropIndex("IX_PlantillasRequisitos_PuestoId", "PlantillasRequisitos");
            migrationBuilder.DropColumn("PuestoId", "PlantillasRequisitos");
        }
    }
}
