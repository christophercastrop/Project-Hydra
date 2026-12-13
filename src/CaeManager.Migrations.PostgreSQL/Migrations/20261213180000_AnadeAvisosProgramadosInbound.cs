using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>B-31.2. Sin siembra ni envío. La retirada del Tenant propietario arrastra las tres tablas.</summary>
    public partial class AnadeAvisosProgramadosInbound : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ReglasAvisoInbound",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    Nombre = table.Column<string>(type: "text", nullable: false),
                    DeSerie = table.Column<bool>(type: "boolean", nullable: false),
                    Activa = table.Column<bool>(type: "boolean", nullable: false),
                    ActivaDesde = table.Column<DateOnly>(type: "date", nullable: false),
                    Disparador = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    DiasUmbral = table.Column<int>(type: "integer", nullable: false),
                    RepetirCadaDias = table.Column<int>(type: "integer", nullable: false),
                    Estados = table.Column<int[]>(type: "integer[]", nullable: false),
                    DiaResumen = table.Column<int>(type: "integer", nullable: true),
                    Retirada = table.Column<bool>(type: "boolean", nullable: false),
                    Revision = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReglasAvisoInbound", x => x.Id);
                    table.UniqueConstraint("AK_ReglasAvisoInbound_TenantId_Id", x => new { x.TenantId, x.Id });
                    table.CheckConstraint("CK_ReglasAvisoInbound_Configuracion",
                        """
                        "Revision" > 0 AND btrim("Nombre") <> '' AND NOT ("Retirada" AND ("DeSerie" OR "Activa"))
                        """);
                    table.CheckConstraint("CK_ReglasAvisoInbound_Serie",
                        """
                        NOT "DeSerie" OR (
                            ("Disparador" = 'Vencimiento' AND "Nombre" IN ('Vencimiento a 30 días', 'Vencimiento a 15 días', 'Vencimiento a 7 días'))
                            OR ("Disparador" = 'EstadoDelRequerimiento' AND "Nombre" = 'Rechazo inmediato')
                            OR ("Disparador" = 'ResumenPeriodico' AND "Nombre" = 'Resumen semanal'))
                        """);
                    table.CheckConstraint("CK_ReglasAvisoInbound_Pauta",
                        """
                        "RepetirCadaDias" BETWEEN 0 AND 30 AND "DiasUmbral" BETWEEN 0 AND 90
                        AND ("Disparador" = 'Vencimiento' OR "DiasUmbral" = 0)
                        AND ("Disparador" IN ('Vencimiento', 'EstadoDelRequerimiento') OR "RepetirCadaDias" = 0)
                        AND (("Disparador" = 'ResumenPeriodico') = ("DiaResumen" IS NOT NULL))
                        AND ("DiaResumen" IS NULL OR "DiaResumen" BETWEEN 1 AND 5)
                        AND (("Disparador" IN ('Vencimiento', 'DocumentoNuevo', 'ResumenPeriodico') AND cardinality("Estados") = 0)
                            OR ("Disparador" = 'EstadoDelRequerimiento' AND cardinality("Estados") BETWEEN 1 AND 4
                                AND "Estados" = array_remove(ARRAY[
                                    CASE WHEN 2 = ANY("Estados") THEN 2 END, CASE WHEN 3 = ANY("Estados") THEN 3 END,
                                    CASE WHEN 4 = ANY("Estados") THEN 4 END, CASE WHEN 5 = ANY("Estados") THEN 5 END], NULL)
                                AND ("RepetirCadaDias" > 0 OR ("DeSerie" AND "Estados" = ARRAY[2,4]))))
                        """);
                });
            migrationBuilder.CreateIndex("UX_ReglasAvisoInbound_Serie", "ReglasAvisoInbound",
                new[] { "TenantId", "Nombre" }, unique: true, filter: "\"DeSerie\"");

            migrationBuilder.CreateTable(
                name: "GruposDestinoAvisoInbound",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_GruposDestinoAvisoInbound", x => x.Id);
                    table.UniqueConstraint("AK_GruposDestinoAvisoInbound_TenantId_Id", x => new { x.TenantId, x.Id });
                });

            migrationBuilder.CreateTable(
                name: "AvisosProgramados",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    GrupoDestinoId = table.Column<Guid>(type: "uuid", nullable: false),
                    ReglaId = table.Column<Guid>(type: "uuid", nullable: false),
                    HechoId = table.Column<Guid>(type: "uuid", nullable: true),
                    DiaPrevisto = table.Column<DateOnly>(type: "date", nullable: false),
                    ToleranciaHasta = table.Column<DateOnly>(type: "date", nullable: true),
                    Estado = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    Intentos = table.Column<int>(type: "integer", nullable: false),
                    EntregadoEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AvisosProgramados", x => x.Id);
                    table.CheckConstraint("CK_AvisosProgramados_Hecho",
                        """
                        ("HechoId" IS NULL OR "HechoId" <> '00000000-0000-0000-0000-000000000000')
                        AND ("ToleranciaHasta" IS NULL OR ("HechoId" IS NOT NULL AND "ToleranciaHasta" >= "DiaPrevisto"))
                        """);
                    table.CheckConstraint("CK_AvisosProgramados_Entrega",
                        """
                        "Intentos" >= 0 AND ("Estado" = 'Pendiente' OR ("Intentos" > 0 AND "Estado" IN ('EnCurso', 'Entregado')))
                        AND (("Estado" = 'Entregado') = ("EntregadoEnUtc" IS NOT NULL))
                        """);
                    table.ForeignKey("FK_AvisosProgramados_Regla", x => new { x.TenantId, x.ReglaId },
                        "ReglasAvisoInbound", principalColumns: new[] { "TenantId", "Id" }, onDelete: ReferentialAction.Cascade);
                    table.ForeignKey("FK_AvisosProgramados_Grupo", x => new { x.TenantId, x.GrupoDestinoId },
                        "GruposDestinoAvisoInbound", principalColumns: new[] { "TenantId", "Id" }, onDelete: ReferentialAction.Cascade);
                });
            migrationBuilder.CreateIndex("IX_AvisosProgramados_TenantId_ReglaId", "AvisosProgramados",
                new[] { "TenantId", "ReglaId" });
            migrationBuilder.CreateIndex("IX_AvisosProgramados_TenantId_DiaPrevisto", "AvisosProgramados",
                new[] { "TenantId", "DiaPrevisto" }, filter: "\"Estado\" = 'Pendiente'");
            migrationBuilder.CreateIndex("UX_AvisosProgramados_Ocurrencia", "AvisosProgramados",
                new[] { "TenantId", "GrupoDestinoId", "ReglaId", "HechoId", "DiaPrevisto" }, unique: true)
                .Annotation("Npgsql:NullsDistinct", false);

            migrationBuilder.Sql("""
                ALTER TABLE public."ReglasAvisoInbound" ENABLE ROW LEVEL SECURITY;
                ALTER TABLE ONLY public."ReglasAvisoInbound" FORCE ROW LEVEL SECURITY;
                CREATE POLICY aislamiento_tenant ON public."ReglasAvisoInbound"
                    USING ("TenantId" = (SELECT public.app_ctx_tenant_id()))
                    WITH CHECK ("TenantId" = (SELECT public.app_ctx_tenant_id()));
                ALTER TABLE public."GruposDestinoAvisoInbound" ENABLE ROW LEVEL SECURITY;
                ALTER TABLE ONLY public."GruposDestinoAvisoInbound" FORCE ROW LEVEL SECURITY;
                CREATE POLICY aislamiento_tenant ON public."GruposDestinoAvisoInbound"
                    USING ("TenantId" = (SELECT public.app_ctx_tenant_id()))
                    WITH CHECK ("TenantId" = (SELECT public.app_ctx_tenant_id()));
                ALTER TABLE public."AvisosProgramados" ENABLE ROW LEVEL SECURITY;
                ALTER TABLE ONLY public."AvisosProgramados" FORCE ROW LEVEL SECURITY;
                CREATE POLICY aislamiento_tenant ON public."AvisosProgramados"
                    USING ("TenantId" = (SELECT public.app_ctx_tenant_id()))
                    WITH CHECK ("TenantId" = (SELECT public.app_ctx_tenant_id()));
                REVOKE ALL ON TABLE public."ReglasAvisoInbound", public."GruposDestinoAvisoInbound", public."AvisosProgramados"
                    FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
                GRANT SELECT, INSERT ON TABLE public."ReglasAvisoInbound", public."GruposDestinoAvisoInbound",
                    public."AvisosProgramados" TO cae_app_runtime;
                GRANT UPDATE ("Nombre", "Disparador", "DiasUmbral", "RepetirCadaDias", "Estados", "DiaResumen",
                    "Activa", "ActivaDesde", "Retirada", "Revision") ON public."ReglasAvisoInbound" TO cae_app_runtime;
                GRANT UPDATE ("Estado", "Intentos", "EntregadoEnUtc") ON public."AvisosProgramados" TO cae_app_runtime;

                CREATE FUNCTION public.validar_regla_aviso_inbound() RETURNS trigger
                    LANGUAGE plpgsql SECURITY INVOKER
                    SET search_path TO 'pg_catalog', 'pg_temp'
                    AS $$
                BEGIN
                    IF public.app_ctx_tenant_id() IS DISTINCT FROM NEW."TenantId" OR public.app_ctx_usuario_id() IS NULL THEN
                        RAISE EXCEPTION 'Se requiere el contexto firmado del Tenant TCE y del usuario.' USING ERRCODE = '42501';
                    END IF;
                    IF TG_OP = 'UPDATE' THEN
                        IF OLD."Retirada" OR NEW."Revision" <= OLD."Revision"
                           OR (OLD."DeSerie" AND (NEW."Nombre", NEW."Disparador") IS DISTINCT FROM (OLD."Nombre", OLD."Disparador")) THEN
                            RAISE EXCEPTION 'Cambio de regla de aviso no válido.'
                                USING ERRCODE = 'check_violation', CONSTRAINT = 'TR_ReglasAvisoInbound_Cambio';
                        END IF;
                    END IF;
                    RETURN NEW;
                END;
                $$;
                REVOKE ALL ON FUNCTION public.validar_regla_aviso_inbound()
                    FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
                CREATE TRIGGER "TR_ReglasAvisoInbound_Cambio" BEFORE INSERT OR UPDATE ON public."ReglasAvisoInbound"
                    FOR EACH ROW EXECUTE FUNCTION public.validar_regla_aviso_inbound();

                CREATE FUNCTION public.validar_aviso_programado_inbound() RETURNS trigger
                    LANGUAGE plpgsql SECURITY INVOKER
                    SET search_path TO 'pg_catalog', 'pg_temp'
                    AS $$
                DECLARE
                    regla record;
                BEGIN
                    IF public.app_ctx_tenant_id() IS DISTINCT FROM NEW."TenantId" THEN
                        RAISE EXCEPTION 'Se requiere el contexto firmado del Tenant TCE.' USING ERRCODE = '42501';
                    END IF;
                    IF TG_OP = 'INSERT' OR NEW."Estado" = 'EnCurso' THEN
                        SELECT "Disparador", "Activa", "ActivaDesde" INTO regla FROM public."ReglasAvisoInbound"
                        WHERE "TenantId" = NEW."TenantId" AND "Id" = NEW."ReglaId" FOR SHARE;
                        IF NOT FOUND THEN
                            -- La FK compuesta rechaza la referencia inexistente o de otro Tenant.
                            RETURN NEW;
                        END IF;
                        IF NOT regla."Activa" OR NEW."DiaPrevisto" < regla."ActivaDesde"
                           OR (regla."Disparador" = 'ResumenPeriodico') <> (NEW."HechoId" IS NULL) THEN
                            RAISE EXCEPTION 'El aviso no corresponde a la regla activa.'
                                USING ERRCODE = 'check_violation', CONSTRAINT = 'TR_AvisosProgramados_Regla';
                        END IF;
                    END IF;
                    IF TG_OP = 'INSERT' THEN
                        IF NEW."Estado" <> 'Pendiente' OR NEW."Intentos" <> 0 THEN
                            RAISE EXCEPTION 'El aviso debe nacer pendiente y sin intentos.'
                                USING ERRCODE = 'check_violation', CONSTRAINT = 'TR_AvisosProgramados_Alta';
                        END IF;
                    ELSIF NOT (
                        (OLD."Estado" = 'Pendiente' AND NEW."Estado" = 'EnCurso' AND NEW."Intentos" = OLD."Intentos" + 1)
                        OR (OLD."Estado" = 'EnCurso' AND NEW."Estado" IN ('Pendiente', 'Entregado') AND NEW."Intentos" = OLD."Intentos")
                    ) THEN
                        RAISE EXCEPTION 'Transición de entrega no válida.'
                            USING ERRCODE = 'check_violation', CONSTRAINT = 'TR_AvisosProgramados_Entrega';
                    END IF;
                    RETURN NEW;
                END;
                $$;
                REVOKE ALL ON FUNCTION public.validar_aviso_programado_inbound()
                    FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
                CREATE TRIGGER "TR_AvisosProgramados_Entrega" BEFORE INSERT OR UPDATE ON public."AvisosProgramados"
                    FOR EACH ROW EXECUTE FUNCTION public.validar_aviso_programado_inbound();
                """);

            // Las únicas FK sobre una tabla ya en uso se añaden al final para acortar el bloqueo de Tenants.
            migrationBuilder.AddForeignKey("FK_ReglasAvisoInbound_Tenants_TenantId", "ReglasAvisoInbound",
                "TenantId", "Tenants", principalColumn: "Id", onDelete: ReferentialAction.Cascade);
            migrationBuilder.AddForeignKey("FK_GruposDestinoAvisoInbound_Tenants_TenantId", "GruposDestinoAvisoInbound",
                "TenantId", "Tenants", principalColumn: "Id", onDelete: ReferentialAction.Cascade);
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $aislamiento$
                BEGIN
                    IF pg_catalog.current_setting('transaction_isolation') <> 'read committed' THEN
                        RAISE EXCEPTION 'La reversión requiere READ COMMITTED.' USING ERRCODE = '25000';
                    END IF;
                END
                $aislamiento$;
                LOCK TABLE public."ReglasAvisoInbound", public."GruposDestinoAvisoInbound", public."AvisosProgramados"
                    IN ACCESS EXCLUSIVE MODE;
                ALTER TABLE ONLY public."ReglasAvisoInbound" NO FORCE ROW LEVEL SECURITY;
                ALTER TABLE ONLY public."GruposDestinoAvisoInbound" NO FORCE ROW LEVEL SECURITY;
                ALTER TABLE ONLY public."AvisosProgramados" NO FORCE ROW LEVEL SECURITY;
                DO $migracion$
                BEGIN
                    IF pg_catalog.row_security_active('public."ReglasAvisoInbound"'::regclass)
                       OR pg_catalog.row_security_active('public."GruposDestinoAvisoInbound"'::regclass)
                       OR pg_catalog.row_security_active('public."AvisosProgramados"'::regclass) THEN
                        RAISE EXCEPTION 'El migrador debe ver todos los Tenants propietarios.' USING ERRCODE = '42501';
                    END IF;
                    IF EXISTS (SELECT 1 FROM public."ReglasAvisoInbound")
                       OR EXISTS (SELECT 1 FROM public."GruposDestinoAvisoInbound")
                       OR EXISTS (SELECT 1 FROM public."AvisosProgramados") THEN
                        RAISE EXCEPTION 'No se pueden descartar reglas, grupos ni avisos programados.';
                    END IF;
                END
                $migracion$;
                """);
            migrationBuilder.DropTable("AvisosProgramados");
            migrationBuilder.DropTable("GruposDestinoAvisoInbound");
            migrationBuilder.DropTable("ReglasAvisoInbound");
            migrationBuilder.Sql("""
                DROP FUNCTION public.validar_aviso_programado_inbound();
                DROP FUNCTION public.validar_regla_aviso_inbound();
                """);
        }
    }
}
