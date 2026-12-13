using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>B-31.2. Sin siembra ni envío. La retirada del Tenant propietario incluye los vínculos a Centros.</summary>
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
                    Nombre = table.Column<string>(type: "text", maxLength: 200, nullable: false),
                    DeSerie = table.Column<bool>(type: "boolean", nullable: false),
                    Activa = table.Column<bool>(type: "boolean", nullable: false),
                    ActivaDesde = table.Column<DateOnly>(type: "date", nullable: false),
                    Disparador = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    DiasUmbral = table.Column<int>(type: "integer", nullable: false),
                    RepetirCadaDias = table.Column<int>(type: "integer", nullable: false),
                    Estados = table.Column<int[]>(type: "integer[]", nullable: false),
                    DiaResumen = table.Column<int>(type: "integer", nullable: true),
                    TodosLosCentros = table.Column<bool>(type: "boolean", nullable: false),
                    PorCorreo = table.Column<bool>(type: "boolean", nullable: false),
                    AlIniciarSesion = table.Column<bool>(type: "boolean", nullable: false),
                    Asunto = table.Column<string>(type: "text", maxLength: 200, nullable: false),
                    Cuerpo = table.Column<string>(type: "text", maxLength: 4000, nullable: false),
                    Retirada = table.Column<bool>(type: "boolean", nullable: false),
                    RevisionProgramacion = table.Column<int>(type: "integer", nullable: false),
                    Revision = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReglasAvisoInbound", x => x.Id);
                    table.UniqueConstraint("AK_ReglasAvisoInbound_TenantId_Id", x => new { x.TenantId, x.Id });
                    table.CheckConstraint("CK_ReglasAvisoInbound_Configuracion",
                        """
                        "Revision" > 0 AND NOT ("Retirada" AND ("DeSerie" OR "Activa"))
                        AND ("PorCorreo" OR "AlIniciarSesion")
                        AND char_length("Nombre") <= 200 AND char_length("Asunto") <= 200 AND char_length("Cuerpo") <= 4000
                        AND "Nombre" COLLATE "C" !~ U&'[\0001-\001F\007F-\009F]'
                        AND "Asunto" COLLATE "C" !~ U&'[\0001-\001F\007F-\009F]'
                        AND "Cuerpo" COLLATE "C" !~ U&'[\0001-\0008\000B\000C\000E-\001F\007F-\009F]'
                        AND "Nombre" COLLATE "C" ~ U&'[^ \00A0\1680\2000-\200A\2028\2029\202F\205F\3000]'
                        AND "Asunto" COLLATE "C" ~ U&'[^ \00A0\1680\2000-\200A\2028\2029\202F\205F\3000]'
                        AND "Cuerpo" COLLATE "C" ~ U&'[^ \0009\000A\000D\00A0\1680\2000-\200A\2028\2029\202F\205F\3000]'
                        """.ReplaceLineEndings("\n"));
                    table.CheckConstraint("CK_ReglasAvisoInbound_Serie",
                        """
                        NOT "DeSerie" OR (
                            ("Disparador" = 'Vencimiento' AND "Nombre" IN ('Vencimiento a 30 días', 'Vencimiento a 15 días', 'Vencimiento a 7 días'))
                            OR ("Disparador" = 'EstadoDelRequerimiento' AND "Nombre" = 'Rechazo inmediato')
                            OR ("Disparador" = 'ResumenPeriodico' AND "Nombre" = 'Resumen semanal'))
                        """.ReplaceLineEndings("\n"));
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
                        """.ReplaceLineEndings("\n"));
                });
            migrationBuilder.CreateIndex("UX_ReglasAvisoInbound_Serie", "ReglasAvisoInbound",
                new[] { "TenantId", "Nombre" }, unique: true, filter: "\"DeSerie\"");

            migrationBuilder.CreateTable(
                name: "ReglasAvisoCentrosInbound",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ReglaId = table.Column<Guid>(type: "uuid", nullable: false),
                    CentroId = table.Column<Guid>(type: "uuid", nullable: false),
                    CreadoEl = table.Column<DateOnly>(type: "date", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReglasAvisoCentrosInbound", x => x.Id);
                    table.ForeignKey("FK_ReglasAvisoCentrosInbound_Regla", x => new { x.TenantId, x.ReglaId },
                        "ReglasAvisoInbound", principalColumns: new[] { "TenantId", "Id" }, onDelete: ReferentialAction.Cascade);
                });
            migrationBuilder.CreateIndex("UX_ReglasAvisoCentrosInbound_Unico", "ReglasAvisoCentrosInbound",
                new[] { "TenantId", "ReglaId", "CentroId" }, unique: true);
            migrationBuilder.CreateIndex("IX_ReglasAvisoCentrosInbound_TenantId_CentroId", "ReglasAvisoCentrosInbound",
                new[] { "TenantId", "CentroId" });

            migrationBuilder.CreateTable(
                name: "GruposDestinoAvisoInbound",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    Destino = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_GruposDestinoAvisoInbound", x => x.Id);
                    table.UniqueConstraint("AK_GruposDestinoAvisoInbound_TenantId_Id", x => new { x.TenantId, x.Id });
                    table.CheckConstraint("CK_GruposDestinoAvisoInbound_Interno", "\"Destino\" = 'GestoresCaeInternos'");
                });
            migrationBuilder.CreateIndex("UX_GruposDestinoAvisoInbound_Destino", "GruposDestinoAvisoInbound",
                new[] { "TenantId", "Destino" }, unique: true);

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
                    ReservadoEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    EntregadoEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AvisosProgramados", x => x.Id);
                    table.CheckConstraint("CK_AvisosProgramados_Hecho",
                        """
                        ("HechoId" IS NULL OR "HechoId" <> '00000000-0000-0000-0000-000000000000')
                        AND ("ToleranciaHasta" IS NULL OR ("HechoId" IS NOT NULL AND "ToleranciaHasta" >= "DiaPrevisto"))
                        """.ReplaceLineEndings("\n"));
                    table.CheckConstraint("CK_AvisosProgramados_Entrega",
                        """
                        "Intentos" >= 0 AND ("Estado" = 'Pendiente' OR ("Intentos" > 0 AND "Estado" IN ('EnCurso', 'Entregado')))
                        AND (("Estado" = 'EnCurso') = ("ReservadoEnUtc" IS NOT NULL))
                        AND (("Estado" = 'Entregado') = ("EntregadoEnUtc" IS NOT NULL))
                        """.ReplaceLineEndings("\n"));
                    table.ForeignKey("FK_AvisosProgramados_Regla", x => new { x.TenantId, x.ReglaId },
                        "ReglasAvisoInbound", principalColumns: new[] { "TenantId", "Id" }, onDelete: ReferentialAction.Cascade);
                    table.ForeignKey("FK_AvisosProgramados_Grupo", x => new { x.TenantId, x.GrupoDestinoId },
                        "GruposDestinoAvisoInbound", principalColumns: new[] { "TenantId", "Id" }, onDelete: ReferentialAction.Cascade);
                });
            migrationBuilder.CreateIndex("IX_AvisosProgramados_TenantId_ReglaId", "AvisosProgramados",
                new[] { "TenantId", "ReglaId" });
            migrationBuilder.CreateIndex("IX_AvisosProgramados_TenantId_DiaPrevisto", "AvisosProgramados",
                new[] { "TenantId", "DiaPrevisto" }, filter: "\"Estado\" <> 'Entregado'");
            migrationBuilder.CreateIndex("UX_AvisosProgramados_Ocurrencia", "AvisosProgramados",
                new[] { "TenantId", "GrupoDestinoId", "ReglaId", "HechoId", "DiaPrevisto" }, unique: true)
                .Annotation("Npgsql:NullsDistinct", false);

            migrationBuilder.Sql("""
                ALTER TABLE public."ReglasAvisoInbound" ENABLE ROW LEVEL SECURITY;
                ALTER TABLE ONLY public."ReglasAvisoInbound" FORCE ROW LEVEL SECURITY;
                CREATE POLICY aislamiento_tenant ON public."ReglasAvisoInbound"
                    USING ("TenantId" = (SELECT public.app_ctx_tenant_id()))
                    WITH CHECK ("TenantId" = (SELECT public.app_ctx_tenant_id()));
                ALTER TABLE public."ReglasAvisoCentrosInbound" ENABLE ROW LEVEL SECURITY;
                ALTER TABLE ONLY public."ReglasAvisoCentrosInbound" FORCE ROW LEVEL SECURITY;
                CREATE POLICY aislamiento_tenant ON public."ReglasAvisoCentrosInbound"
                    USING ("TenantId" = (SELECT public.app_ctx_tenant_id()))
                    WITH CHECK ("TenantId" = (SELECT public.app_ctx_tenant_id()));
                CREATE POLICY alta_vinculo ON public."ReglasAvisoCentrosInbound" AS RESTRICTIVE FOR INSERT
                    WITH CHECK ((SELECT public.app_ctx_usuario_id()) IS NOT NULL);
                CREATE POLICY baja_vinculo ON public."ReglasAvisoCentrosInbound" AS RESTRICTIVE FOR DELETE
                    USING ((SELECT public.app_ctx_usuario_id()) IS NOT NULL);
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
                REVOKE ALL ON TABLE public."ReglasAvisoInbound", public."ReglasAvisoCentrosInbound",
                    public."GruposDestinoAvisoInbound", public."AvisosProgramados"
                    FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
                REVOKE SELECT ON TABLE public."ReglasAvisoInbound" FROM cae_app_soporte;
                GRANT SELECT ("Id", "TenantId", "Nombre", "DeSerie", "Activa", "ActivaDesde", "Disparador",
                    "DiasUmbral", "RepetirCadaDias", "Estados", "DiaResumen", "TodosLosCentros", "PorCorreo",
                    "AlIniciarSesion", "Asunto", "Retirada", "RevisionProgramacion", "Revision")
                    ON TABLE public."ReglasAvisoInbound" TO cae_app_soporte;
                GRANT SELECT, INSERT, DELETE ON TABLE public."ReglasAvisoCentrosInbound" TO cae_app_runtime;
                GRANT SELECT, INSERT ON TABLE public."ReglasAvisoInbound", public."GruposDestinoAvisoInbound",
                    public."AvisosProgramados" TO cae_app_runtime;
                GRANT UPDATE ("Nombre", "Disparador", "DiasUmbral", "RepetirCadaDias", "Estados", "DiaResumen",
                    "TodosLosCentros", "PorCorreo", "AlIniciarSesion", "Asunto", "Cuerpo",
                    "Activa", "ActivaDesde", "Retirada", "Revision", "RevisionProgramacion") ON public."ReglasAvisoInbound" TO cae_app_runtime;
                GRANT UPDATE ("Estado", "Intentos", "ReservadoEnUtc", "EntregadoEnUtc") ON public."AvisosProgramados" TO cae_app_runtime;

                -- Marcas internas de PostgreSQL. El xid8 cubre los puntos de guardado y el inicio distingue restauraciones.
                ALTER TABLE public."ReglasAvisoInbound"
                    ADD COLUMN "TransaccionDeRevision" xid8 NOT NULL,
                    ADD COLUMN "InicioTransaccionDeRevision" timestamp with time zone NOT NULL;
                CREATE FUNCTION public.validar_regla_aviso_inbound() RETURNS trigger
                    LANGUAGE plpgsql SECURITY INVOKER
                    SET search_path TO 'pg_catalog', 'pg_temp'
                    AS $$
                BEGIN
                    IF public.app_ctx_tenant_id() IS DISTINCT FROM NEW."TenantId" THEN
                        RAISE EXCEPTION 'Se requiere el contexto firmado del Tenant TCE.' USING ERRCODE = '42501';
                    END IF;
                    -- El sexto campo de la carga firmada v1 distingue el ámbito explícito de Sistema.
                    IF public.app_ctx_usuario_id() IS NULL AND (
                        TG_OP = 'INSERT' AND split_part(current_setting('app.contexto', true), '|', 6) = 'ambito'
                        AND NEW."DeSerie" AND NEW."Activa" AND NOT NEW."Retirada" AND NEW."TodosLosCentros"
                        AND NEW."ActivaDesde" = (statement_timestamp() AT TIME ZONE 'Europe/Madrid')::date
                        AND NEW."Revision" = 1 AND NEW."RevisionProgramacion" = 1
                        AND NEW."PorCorreo" AND NOT NEW."AlIniciarSesion" AND NEW."RepetirCadaDias" = 0
                        AND NEW."Asunto" = NEW."Nombre"
                        AND NEW."Cuerpo" = CASE WHEN NEW."Disparador" = 'ResumenPeriodico'
                            THEN 'Revisa el resumen semanal de requerimientos del Centro {Centro}.'
                            ELSE 'Revisa el requerimiento «{requerimiento}» del Centro {Centro}.' END
                        AND EXISTS (
                            SELECT 1 FROM (VALUES
                                ('Resumen semanal', 'ResumenPeriodico', 0, 1, ARRAY[]::integer[]),
                                ('Vencimiento a 30 días', 'Vencimiento', 30, NULL, ARRAY[]::integer[]),
                                ('Vencimiento a 15 días', 'Vencimiento', 15, NULL, ARRAY[]::integer[]),
                                ('Vencimiento a 7 días', 'Vencimiento', 7, NULL, ARRAY[]::integer[]),
                                ('Rechazo inmediato', 'EstadoDelRequerimiento', 0, NULL, ARRAY[2,4])
                            ) AS serie(nombre, disparador, dias, dia, estados)
                            WHERE (serie.nombre, serie.disparador, serie.dias, serie.dia, serie.estados)
                                IS NOT DISTINCT FROM (NEW."Nombre", NEW."Disparador", NEW."DiasUmbral", NEW."DiaResumen", NEW."Estados"))
                    ) IS NOT TRUE THEN
                        RAISE EXCEPTION 'Sin usuario solo se admite el alta inicial de serie por Sistema.' USING ERRCODE = '42501';
                    END IF;
                    IF TG_OP = 'UPDATE' THEN
                        IF OLD."Retirada" OR NEW."Revision" <= OLD."Revision"
                           OR NEW."ActivaDesde" < OLD."ActivaDesde"
                           OR (OLD."DeSerie" AND (NEW."Nombre", NEW."Disparador") IS DISTINCT FROM (OLD."Nombre", OLD."Disparador")) THEN
                            RAISE EXCEPTION 'Cambio de regla de aviso no válido.'
                                USING ERRCODE = 'check_violation', CONSTRAINT = 'TR_ReglasAvisoInbound_Cambio';
                        END IF;
                        IF (NEW."Activa", NEW."ActivaDesde", NEW."Retirada", NEW."TodosLosCentros", NEW."PorCorreo",
                            NEW."AlIniciarSesion", NEW."Disparador", NEW."DiasUmbral", NEW."RepetirCadaDias", NEW."DiaResumen", NEW."Estados")
                            IS DISTINCT FROM (OLD."Activa", OLD."ActivaDesde", OLD."Retirada", OLD."TodosLosCentros", OLD."PorCorreo",
                            OLD."AlIniciarSesion", OLD."Disparador", OLD."DiasUmbral", OLD."RepetirCadaDias", OLD."DiaResumen", OLD."Estados")
                            AND NEW."RevisionProgramacion" = OLD."RevisionProgramacion" THEN
                            NEW."RevisionProgramacion" := NEW."Revision";
                        END IF;
                        IF NEW."RevisionProgramacion" <> OLD."RevisionProgramacion"
                            AND NEW."RevisionProgramacion" <= OLD."Revision" THEN
                            RAISE EXCEPTION 'Revisión de programación obsoleta.' USING ERRCODE = 'check_violation';
                        END IF;
                    END IF;
                    IF NEW."RevisionProgramacion" NOT BETWEEN 1 AND NEW."Revision" THEN
                        RAISE EXCEPTION 'Revisión de programación no válida.' USING ERRCODE = 'check_violation';
                    END IF;
                    -- Toda edición, incluido el cambio de TodosLosCentros, exige una revisión mayor.
                    NEW."TransaccionDeRevision" := pg_current_xact_id();
                    NEW."InicioTransaccionDeRevision" := transaction_timestamp();
                    RETURN NEW;
                END;
                $$;
                REVOKE ALL ON FUNCTION public.validar_regla_aviso_inbound()
                    FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
                CREATE TRIGGER "TR_ReglasAvisoInbound_Cambio" BEFORE INSERT OR UPDATE ON public."ReglasAvisoInbound"
                    FOR EACH ROW EXECUTE FUNCTION public.validar_regla_aviso_inbound();

                CREATE FUNCTION public.fechar_centro_aviso_inbound() RETURNS trigger
                    LANGUAGE plpgsql SECURITY INVOKER
                    SET search_path TO 'pg_catalog', 'pg_temp'
                    AS $$
                BEGIN
                    NEW."CreadoEl" := (statement_timestamp() AT TIME ZONE 'Europe/Madrid')::date;
                    RETURN NEW;
                END;
                $$;
                REVOKE ALL ON FUNCTION public.fechar_centro_aviso_inbound()
                    FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
                CREATE TRIGGER "TR_ReglasAvisoCentrosInbound_Fecha" BEFORE INSERT ON public."ReglasAvisoCentrosInbound"
                    FOR EACH ROW EXECUTE FUNCTION public.fechar_centro_aviso_inbound();

                -- EF puede escribir el vínculo antes que la revisión. Se comprueba el resultado de la transacción.
                -- Borrar incluso el último vínculo solo reduce la selección, nunca activa TodosLosCentros.
                CREATE FUNCTION public.validar_centros_aviso_inbound() RETURNS trigger
                    LANGUAGE plpgsql SECURITY INVOKER
                    SET search_path TO 'pg_catalog', 'pg_temp'
                    AS $$
                BEGIN
                    IF public.app_ctx_tenant_id() IS DISTINCT FROM NEW."TenantId" THEN
                        RAISE EXCEPTION 'Se requiere el contexto firmado del Tenant TCE.' USING ERRCODE = '42501';
                    END IF;
                    IF TG_OP = 'INSERT' THEN
                        IF NOT EXISTS (
                            SELECT 1 FROM public."ReglasAvisoInbound" r
                            WHERE r."TenantId" = NEW."TenantId" AND r."Id" = NEW."ReglaId"
                              AND NOT r."Retirada" AND NOT r."TodosLosCentros"
                              AND r."TransaccionDeRevision" = pg_current_xact_id()
                              AND r."InicioTransaccionDeRevision" = transaction_timestamp()) THEN
                            RAISE EXCEPTION 'El alta de un Centro requiere revisar una regla no retirada de Centros seleccionados.'
                                USING ERRCODE = 'check_violation', CONSTRAINT = 'TR_ReglasAvisoCentrosInbound_Alta';
                        END IF;
                    ELSIF EXISTS (
                        SELECT 1 FROM public."ReglasAvisoInbound" r
                        JOIN public."ReglasAvisoCentrosInbound" c ON c."TenantId" = r."TenantId" AND c."ReglaId" = r."Id"
                        WHERE r."TenantId" = NEW."TenantId" AND r."Id" = NEW."Id" AND r."TodosLosCentros") THEN
                        RAISE EXCEPTION 'Una regla para todos los Centros no admite vínculos.'
                            USING ERRCODE = 'check_violation', CONSTRAINT = 'TR_ReglasAvisoInbound_TodosLosCentros';
                    END IF;
                    RETURN NULL;
                END;
                $$;
                REVOKE ALL ON FUNCTION public.validar_centros_aviso_inbound()
                    FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
                CREATE CONSTRAINT TRIGGER "TR_ReglasAvisoCentrosInbound_Alta" AFTER INSERT ON public."ReglasAvisoCentrosInbound"
                    DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION public.validar_centros_aviso_inbound();
                CREATE CONSTRAINT TRIGGER "TR_ReglasAvisoInbound_TodosLosCentros" AFTER UPDATE ON public."ReglasAvisoInbound"
                    DEFERRABLE INITIALLY DEFERRED FOR EACH ROW WHEN (NEW."TodosLosCentros")
                    EXECUTE FUNCTION public.validar_centros_aviso_inbound();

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
                        (OLD."Estado" = 'Pendiente' AND NEW."Estado" = 'EnCurso' AND NEW."Intentos" = OLD."Intentos" + 1
                            AND NEW."ReservadoEnUtc" > statement_timestamp() - interval '5 minutes'
                            AND NEW."ReservadoEnUtc" < statement_timestamp() + interval '5 minutes')
                        OR (OLD."Estado" = 'EnCurso' AND NEW."Intentos" = OLD."Intentos" AND (
                            (NEW."Estado" = 'Pendiente' AND OLD."ReservadoEnUtc" <= statement_timestamp() - interval '3 hours')
                            OR (NEW."Estado" = 'Entregado' AND NEW."EntregadoEnUtc" >= OLD."ReservadoEnUtc")))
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

            // Las FK sobre tablas ya en uso se añaden al final para acortar el bloqueo.
            migrationBuilder.AddForeignKey("FK_ReglasAvisoCentrosInbound_Centro", "ReglasAvisoCentrosInbound",
                new[] { "TenantId", "CentroId" }, "Centros", principalColumns: new[] { "TenantId", "Id" },
                onDelete: ReferentialAction.Restrict);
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
                LOCK TABLE public."ReglasAvisoInbound", public."ReglasAvisoCentrosInbound",
                    public."GruposDestinoAvisoInbound", public."AvisosProgramados"
                    IN ACCESS EXCLUSIVE MODE;
                ALTER TABLE ONLY public."ReglasAvisoCentrosInbound" NO FORCE ROW LEVEL SECURITY;
                ALTER TABLE ONLY public."ReglasAvisoInbound" NO FORCE ROW LEVEL SECURITY;
                ALTER TABLE ONLY public."GruposDestinoAvisoInbound" NO FORCE ROW LEVEL SECURITY;
                ALTER TABLE ONLY public."AvisosProgramados" NO FORCE ROW LEVEL SECURITY;
                DO $migracion$
                BEGIN
                    IF pg_catalog.row_security_active('public."ReglasAvisoInbound"'::regclass)
                       OR pg_catalog.row_security_active('public."ReglasAvisoCentrosInbound"'::regclass)
                       OR pg_catalog.row_security_active('public."GruposDestinoAvisoInbound"'::regclass)
                       OR pg_catalog.row_security_active('public."AvisosProgramados"'::regclass) THEN
                        RAISE EXCEPTION 'El migrador debe ver todos los Tenants propietarios.' USING ERRCODE = '42501';
                    END IF;
                    IF EXISTS (SELECT 1 FROM public."ReglasAvisoInbound")
                       OR EXISTS (SELECT 1 FROM public."ReglasAvisoCentrosInbound")
                       OR EXISTS (SELECT 1 FROM public."GruposDestinoAvisoInbound")
                       OR EXISTS (SELECT 1 FROM public."AvisosProgramados") THEN
                        RAISE EXCEPTION 'No se pueden descartar reglas, grupos ni avisos programados.';
                    END IF;
                END
                $migracion$;
                """);
            migrationBuilder.DropTable("AvisosProgramados");
            migrationBuilder.DropTable("ReglasAvisoCentrosInbound");
            migrationBuilder.DropTable("GruposDestinoAvisoInbound");
            migrationBuilder.DropTable("ReglasAvisoInbound");
            migrationBuilder.Sql("""
                DROP FUNCTION public.validar_aviso_programado_inbound();
                DROP FUNCTION public.validar_centros_aviso_inbound();
                DROP FUNCTION public.fechar_centro_aviso_inbound();
                DROP FUNCTION public.validar_regla_aviso_inbound();
                """);
        }
    }
}
