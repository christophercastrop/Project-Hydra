using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    public partial class AnadeEntregasAvisosInternosInbound : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>("PautaProgramada", "AvisosProgramados", type: "jsonb", nullable: true);
            migrationBuilder.AddColumn<Guid[]>("CentrosOrigen", "AvisosProgramados", type: "uuid[]", nullable: true);
            migrationBuilder.AddColumn<DateOnly>("PrimeraPasadaIntentada", "GruposDestinoAvisoInbound", type: "date", nullable: true);
            migrationBuilder.AddColumn<string>("HuellaReglasCompletadas", "GruposDestinoAvisoInbound",
                type: "character varying(64)", maxLength: 64, nullable: true);
            migrationBuilder.AddColumn<DateOnly>("UltimaPasadaCompletada", "GruposDestinoAvisoInbound", type: "date", nullable: true);
            // Las ocurrencias de la versión anterior carecen de revisión demostrable.
            migrationBuilder.AddColumn<int>("RevisionProgramada", "AvisosProgramados", type: "integer", nullable: true);
            migrationBuilder.AddColumn<string>("MotivoDescarte", "AvisosProgramados",
                type: "character varying(30)", maxLength: 30, nullable: true);
            migrationBuilder.DropIndex("UX_AvisosProgramados_Ocurrencia", "AvisosProgramados");
            migrationBuilder.CreateIndex("UX_AvisosProgramados_Ocurrencia", "AvisosProgramados",
                new[] { "TenantId", "GrupoDestinoId", "ReglaId", "HechoId", "DiaPrevisto" }, unique: true,
                filter: "\"MotivoDescarte\" IS DISTINCT FROM 'RevisionCambiada'")
                .Annotation("Npgsql:NullsDistinct", false);
            migrationBuilder.DropCheckConstraint("CK_AvisosProgramados_Entrega", "AvisosProgramados");
            migrationBuilder.AddCheckConstraint("CK_AvisosProgramados_Entrega", "AvisosProgramados",
                """
                "Intentos" >= 0 AND ("Estado" IN ('Pendiente', 'Descartado') OR ("Intentos" > 0 AND "Estado" IN ('EnCurso', 'Entregado')))
                AND (("Estado" = 'EnCurso') = ("ReservadoEnUtc" IS NOT NULL))
                AND (("Estado" = 'Entregado') = ("EntregadoEnUtc" IS NOT NULL))
                AND ("RevisionProgramada" IS NULL OR "RevisionProgramada" > 0)
                AND (("Estado" = 'Descartado') = ("MotivoDescarte" IS NOT NULL))
                AND ("MotivoDescarte" IS NULL OR "MotivoDescarte" IN ('RevisionCambiada', 'SinDestinatarios'))
                """.ReplaceLineEndings("\n"));
            migrationBuilder.AddUniqueConstraint("AK_AvisosProgramados_TenantId_Id", "AvisosProgramados", new[] { "TenantId", "Id" });
            migrationBuilder.CreateTable(
                name: "EntregasAvisoInbound",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    AvisoId = table.Column<Guid>(type: "uuid", nullable: false),
                    UsuarioId = table.Column<Guid>(type: "uuid", nullable: false),
                    Canal = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    Estado = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false, defaultValue: "Pendiente"),
                    Intento = table.Column<int>(type: "integer", nullable: true),
                    FinalizadaEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    MotivoDescarte = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: true),
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_EntregasAvisoInbound", x => x.Id);
                    table.CheckConstraint("CK_EntregasAvisoInbound_Resultado",
                        """
                        "Canal" IN ('Correo', 'InicioSesion')
                        AND (("Estado" = 'Pendiente' AND "Intento" IS NULL AND "FinalizadaEnUtc" IS NULL AND "MotivoDescarte" IS NULL)
                            OR ("FinalizadaEnUtc" IS NOT NULL AND "Intento" IS NOT NULL AND (
                                ("Estado" = 'Entregado' AND "Intento" > 0 AND "MotivoDescarte" IS NULL)
                                OR ("Estado" = 'Descartado' AND "MotivoDescarte" IS NOT NULL AND (
                                    ("Intento" >= 0 AND "MotivoDescarte" = 'RevisionCambiada')
                                    OR ("Intento" > 0 AND "MotivoDescarte" IN ('DestinatarioNoVigente', 'HechoNoVigente', 'CanalNoVigente')))))))
                        """.ReplaceLineEndings("\n"));
                    table.ForeignKey("FK_EntregasAvisoInbound_Aviso", x => new { x.TenantId, x.AvisoId },
                        "AvisosProgramados", principalColumns: new[] { "TenantId", "Id" }, onDelete: ReferentialAction.Cascade);
                });
            migrationBuilder.CreateIndex("UX_EntregasAvisoInbound_Destinatario", "EntregasAvisoInbound",
                new[] { "TenantId", "AvisoId", "UsuarioId", "Canal" }, unique: true);
            migrationBuilder.Sql("""
                ALTER TABLE public."EntregasAvisoInbound" ENABLE ROW LEVEL SECURITY;
                ALTER TABLE ONLY public."EntregasAvisoInbound" FORCE ROW LEVEL SECURITY;
                CREATE POLICY aislamiento_tenant ON public."EntregasAvisoInbound"
                    USING ("TenantId" = (SELECT public.app_ctx_tenant_id()))
                    WITH CHECK ("TenantId" = (SELECT public.app_ctx_tenant_id()));
                REVOKE ALL ON TABLE public."EntregasAvisoInbound"
                    FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
                GRANT SELECT, INSERT ("Id", "TenantId", "AvisoId", "UsuarioId", "Canal"),
                    UPDATE ("Estado", "Intento", "FinalizadaEnUtc", "MotivoDescarte")
                    ON public."EntregasAvisoInbound" TO cae_app_runtime;
                GRANT UPDATE ("PrimeraPasadaIntentada", "HuellaReglasCompletadas", "UltimaPasadaCompletada") ON public."GruposDestinoAvisoInbound" TO cae_app_runtime;
                GRANT UPDATE ("MotivoDescarte") ON public."AvisosProgramados" TO cae_app_runtime;

                -- Antes de bloquear filas, la edición de reglas toma el bloqueo exclusivo del Tenant TCE.
                -- Las entregas y reservas lo comparten entre sí. Así la invalidación nunca espera al aviso
                -- mientras su reserva o confirmación espera a la regla.
                CREATE FUNCTION public.bloquear_revision_avisos_inbound() RETURNS trigger
                    LANGUAGE plpgsql SECURITY INVOKER SET search_path TO 'pg_catalog', 'pg_temp' AS $$
                DECLARE
                    clave bigint := hashtextextended('inbound.avisos:' || public.app_ctx_tenant_id()::text, 0);
                BEGIN
                    IF TG_TABLE_NAME = 'ReglasAvisoInbound' THEN
                        PERFORM pg_advisory_xact_lock(clave);
                    ELSE
                        PERFORM pg_advisory_xact_lock_shared(clave);
                    END IF;
                    RETURN NULL;
                END;
                $$;
                CREATE TRIGGER "TR_ReglasAvisoInbound_Bloqueo" BEFORE UPDATE ON public."ReglasAvisoInbound"
                    FOR EACH STATEMENT EXECUTE FUNCTION public.bloquear_revision_avisos_inbound();
                CREATE TRIGGER "TR_AvisosProgramados_Bloqueo" BEFORE INSERT OR UPDATE ON public."AvisosProgramados"
                    FOR EACH STATEMENT EXECUTE FUNCTION public.bloquear_revision_avisos_inbound();
                CREATE TRIGGER "TR_EntregasAvisoInbound_Bloqueo" BEFORE INSERT OR UPDATE ON public."EntregasAvisoInbound"
                    FOR EACH STATEMENT EXECUTE FUNCTION public.bloquear_revision_avisos_inbound();

                CREATE FUNCTION public.validar_pasada_aviso_inbound() RETURNS trigger
                    LANGUAGE plpgsql SECURITY INVOKER SET search_path TO 'pg_catalog', 'pg_temp' AS $$
                BEGIN
                    IF OLD."PrimeraPasadaIntentada" IS NOT NULL
                        AND NEW."PrimeraPasadaIntentada" IS DISTINCT FROM OLD."PrimeraPasadaIntentada" THEN
                        RAISE EXCEPTION 'La primera pasada no puede cambiar.' USING ERRCODE = 'check_violation';
                    END IF;
                    IF OLD."UltimaPasadaCompletada" IS NOT NULL AND (NEW."UltimaPasadaCompletada" IS NULL
                        OR NEW."UltimaPasadaCompletada" < OLD."UltimaPasadaCompletada") THEN
                        RAISE EXCEPTION 'La última pasada no puede retroceder.' USING ERRCODE = 'check_violation';
                    END IF;
                    RETURN NEW;
                END;
                $$;
                CREATE TRIGGER "TR_GruposDestinoAvisoInbound_Pasada" BEFORE UPDATE ON public."GruposDestinoAvisoInbound"
                    FOR EACH ROW EXECUTE FUNCTION public.validar_pasada_aviso_inbound();

                -- Se conserva íntegra la validación previa de alta, reserva, liberación y confirmación.
                DROP TRIGGER "TR_AvisosProgramados_Entrega" ON public."AvisosProgramados";
                CREATE TRIGGER "TR_AvisosProgramados_Entrega" BEFORE INSERT OR UPDATE ON public."AvisosProgramados"
                    FOR EACH ROW WHEN (NEW."Estado" <> 'Descartado') EXECUTE FUNCTION public.validar_aviso_programado_inbound();

                CREATE FUNCTION public.validar_revision_aviso_inbound() RETURNS trigger
                    LANGUAGE plpgsql SECURITY INVOKER SET search_path TO 'pg_catalog', 'pg_temp' AS $$
                DECLARE
                    revision integer;
                BEGIN
                    IF public.app_ctx_tenant_id() IS DISTINCT FROM NEW."TenantId" THEN
                        RAISE EXCEPTION 'Falta el Tenant TCE firmado.' USING ERRCODE = '42501';
                    END IF;
                    SELECT "RevisionProgramacion" INTO revision FROM public."ReglasAvisoInbound"
                        WHERE "TenantId" = NEW."TenantId" AND "Id" = NEW."ReglaId" FOR SHARE;
                    IF NOT FOUND THEN
                        RETURN NEW; -- La FK compuesta rechaza el alta.
                    END IF;
                    IF TG_OP = 'INSERT' AND NEW."Estado" <> 'Pendiente' THEN
                        RAISE EXCEPTION 'El aviso debe nacer pendiente.' USING ERRCODE = 'check_violation';
                    END IF;
                    IF NEW."MotivoDescarte" = 'RevisionCambiada' THEN
                        IF OLD."Estado" NOT IN ('Pendiente', 'EnCurso') OR NEW."Intentos" <> OLD."Intentos"
                           OR NEW."RevisionProgramada" >= revision THEN
                            RAISE EXCEPTION 'No procede invalidar el aviso.' USING ERRCODE = 'check_violation';
                        END IF;
                    ELSIF NEW."RevisionProgramada" IS NOT NULL AND NEW."RevisionProgramada" <> revision THEN
                        RAISE EXCEPTION 'La revisión programada ya no está vigente.'
                            USING ERRCODE = 'check_violation', CONSTRAINT = 'TR_AvisosProgramados_Revision';
                    ELSIF TG_OP = 'UPDATE' AND OLD."Estado" = 'Pendiente' AND NEW."Estado" = 'Descartado'
                        AND NEW."MotivoDescarte" = 'SinDestinatarios' THEN
                        IF NEW."Intentos" <> OLD."Intentos" OR EXISTS (
                            SELECT 1 FROM public."EntregasAvisoInbound"
                            WHERE "TenantId" = NEW."TenantId" AND "AvisoId" = NEW."Id") THEN
                            RAISE EXCEPTION 'El descarte directo requiere un aviso sin entregas ni cambio de intento.'
                                USING ERRCODE = 'check_violation', CONSTRAINT = 'TR_AvisosProgramados_SinDestinatarios';
                        END IF;
                    ELSIF TG_OP = 'UPDATE' AND NEW."Estado" IN ('Entregado', 'Descartado') AND (
                        OLD."Estado" <> 'EnCurso' OR NEW."Intentos" <> OLD."Intentos"
                        OR OLD."ReservadoEnUtc" <= statement_timestamp() - interval '3 hours'
                        OR NEW."EntregadoEnUtc" >= OLD."ReservadoEnUtc" + interval '3 hours') THEN
                        RAISE EXCEPTION 'La reserva no está vigente.' USING ERRCODE = 'check_violation';
                    END IF;
                    RETURN NEW;
                END;
                $$;
                CREATE TRIGGER "TR_AvisosProgramados_Revision" BEFORE INSERT OR UPDATE ON public."AvisosProgramados"
                    FOR EACH ROW EXECUTE FUNCTION public.validar_revision_aviso_inbound();

                CREATE FUNCTION public.validar_entrega_aviso_inbound() RETURNS trigger
                    LANGUAGE plpgsql SECURITY INVOKER SET search_path TO 'pg_catalog', 'pg_temp' AS $$
                DECLARE
                    aviso record;
                    regla record;
                BEGIN
                    IF public.app_ctx_tenant_id() IS DISTINCT FROM NEW."TenantId" THEN
                        RAISE EXCEPTION 'Falta el Tenant TCE firmado.' USING ERRCODE = '42501';
                    END IF;
                    SELECT * INTO aviso FROM public."AvisosProgramados"
                        WHERE "TenantId" = NEW."TenantId" AND "Id" = NEW."AvisoId" FOR UPDATE;
                    IF NOT FOUND THEN
                        RETURN NEW; -- La FK compuesta rechaza el alta.
                    END IF;
                    SELECT "RevisionProgramacion", "PorCorreo", "AlIniciarSesion", "Activa" INTO regla
                        FROM public."ReglasAvisoInbound"
                        WHERE "TenantId" = NEW."TenantId" AND "Id" = aviso."ReglaId" FOR SHARE;
                    IF NOT FOUND OR aviso."RevisionProgramada" IS NULL THEN
                        RAISE EXCEPTION 'Falta la revisión de la regla.' USING ERRCODE = 'check_violation';
                    END IF;
                    IF TG_OP = 'UPDATE' THEN
                        IF OLD."Estado" <> 'Pendiente' OR NEW."Estado" = 'Pendiente'
                            OR NEW."Intento" IS DISTINCT FROM aviso."Intentos" THEN
                            RAISE EXCEPTION 'Intento de entrega no vigente.'
                                USING ERRCODE = 'check_violation', CONSTRAINT = 'TR_EntregasAvisoInbound_Intento';
                        END IF;
                        IF NEW."MotivoDescarte" = 'RevisionCambiada' AND regla."RevisionProgramacion" > aviso."RevisionProgramada"
                           AND aviso."MotivoDescarte" = 'RevisionCambiada' THEN
                            RETURN NEW;
                        END IF;
                        -- EF puede escribir el cierre antes que la última entrega. El disparador
                        -- diferido coteja ambas escrituras con la reserva anterior al cierre.
                        IF aviso."Estado" = 'Pendiente' OR aviso."MotivoDescarte" = 'RevisionCambiada'
                            OR NEW."MotivoDescarte" = 'RevisionCambiada'
                            OR (aviso."Estado" = 'EnCurso' AND (
                                aviso."ReservadoEnUtc" <= statement_timestamp() - interval '3 hours'
                                OR NEW."FinalizadaEnUtc" < aviso."ReservadoEnUtc"
                                OR NEW."FinalizadaEnUtc" >= aviso."ReservadoEnUtc" + interval '3 hours')) THEN
                            RAISE EXCEPTION 'La reserva no está vigente.'
                                USING ERRCODE = 'check_violation', CONSTRAINT = 'TR_EntregasAvisoInbound_Reserva';
                        END IF;
                    ELSIF aviso."Estado" <> 'Pendiente' OR aviso."Intentos" <> 0 OR NEW."Estado" <> 'Pendiente' THEN
                        RAISE EXCEPTION 'El aviso ya no admite entregas.' USING ERRCODE = 'check_violation';
                    END IF;
                    IF NOT regla."Activa" OR regla."RevisionProgramacion" <> aviso."RevisionProgramada"
                        OR (NEW."Canal" = 'Correo' AND NOT regla."PorCorreo")
                        OR (NEW."Canal" = 'InicioSesion' AND NOT regla."AlIniciarSesion") THEN
                        RAISE EXCEPTION 'La regla o el canal no están vigentes.' USING ERRCODE = 'check_violation';
                    END IF;
                    RETURN NEW;
                END;
                $$;
                CREATE TRIGGER "TR_EntregasAvisoInbound_Resultado" BEFORE INSERT OR UPDATE ON public."EntregasAvisoInbound"
                    FOR EACH ROW EXECUTE FUNCTION public.validar_entrega_aviso_inbound();

                -- UsuarioId conserva el identificador tras la baja. Solo el alta y la confirmación
                -- requieren la cuenta y el rol de Gestor CAE en el mismo Tenant TCE.
                CREATE FUNCTION public.validar_gestor_cae_aviso_inbound() RETURNS trigger
                    LANGUAGE plpgsql SECURITY INVOKER SET search_path TO 'pg_catalog', 'pg_temp' AS $$
                BEGIN
                    IF NOT EXISTS (
                        SELECT 1 FROM public."AspNetUsers" u
                        JOIN public."AspNetUserRoles" ur ON ur."UserId" = u."Id"
                        JOIN public."AspNetRoles" r ON r."Id" = ur."RoleId"
                        WHERE u."Id" = NEW."UsuarioId" AND u."TenantId" = NEW."TenantId" AND r."Name" = 'GestorCae') THEN
                        RAISE EXCEPTION 'La cuenta debe ser de un Gestor CAE del Tenant TCE.'
                            USING ERRCODE = 'check_violation', CONSTRAINT = 'TR_EntregasAvisoInbound_GestorCae';
                    END IF;
                    RETURN NEW;
                END;
                $$;
                CREATE TRIGGER "TR_EntregasAvisoInbound_GestorCae" AFTER INSERT OR UPDATE ON public."EntregasAvisoInbound"
                    FOR EACH ROW WHEN (NEW."Estado" <> 'Descartado') EXECUTE FUNCTION public.validar_gestor_cae_aviso_inbound();

                CREATE FUNCTION public.validar_cierre_aviso_inbound() RETURNS trigger
                    LANGUAGE plpgsql SECURITY INVOKER SET search_path TO 'pg_catalog', 'pg_temp' AS $$
                BEGIN
                    IF public.app_ctx_tenant_id() IS DISTINCT FROM NEW."TenantId" THEN
                        RAISE EXCEPTION 'Falta el Tenant TCE firmado.' USING ERRCODE = '42501';
                    END IF;
                    IF EXISTS (SELECT 1 FROM public."EntregasAvisoInbound"
                        WHERE "TenantId" = NEW."TenantId" AND "AvisoId" = NEW."Id" AND (
                            "Estado" = 'Pendiente'
                            OR (NEW."MotivoDescarte" = 'SinDestinatarios' AND "Estado" = 'Entregado')
                            OR ("Intento" = NEW."Intentos" AND "MotivoDescarte" IS DISTINCT FROM 'RevisionCambiada'
                                AND ("FinalizadaEnUtc" < OLD."ReservadoEnUtc"
                                    OR "FinalizadaEnUtc" >= OLD."ReservadoEnUtc" + interval '3 hours'))))
                        OR (NEW."Estado" = 'Entregado' AND NOT EXISTS (
                            SELECT 1 FROM public."EntregasAvisoInbound" WHERE "TenantId" = NEW."TenantId"
                                AND "AvisoId" = NEW."Id" AND "Estado" = 'Entregado')) THEN
                        RAISE EXCEPTION 'El cierre no corresponde a las entregas del aviso.'
                            USING ERRCODE = 'check_violation', CONSTRAINT = 'TR_AvisosProgramados_Cierre';
                    END IF;
                    RETURN NEW;
                END;
                $$;
                CREATE CONSTRAINT TRIGGER "TR_AvisosProgramados_Cierre" AFTER UPDATE ON public."AvisosProgramados"
                    DEFERRABLE INITIALLY DEFERRED FOR EACH ROW
                    WHEN (NEW."RevisionProgramada" IS NOT NULL AND NEW."Estado" IN ('Entregado', 'Descartado'))
                    EXECUTE FUNCTION public.validar_cierre_aviso_inbound();

                -- Dos contextos pueden ver sendos resultados parciales. Al confirmar la transacción
                -- seguimos bajo el FOR UPDATE del aviso y EF ya ha escrito su cierre si lo conocía.
                CREATE FUNCTION public.cerrar_aviso_tras_entrega_inbound() RETURNS trigger
                    LANGUAGE plpgsql SECURITY INVOKER SET search_path TO 'pg_catalog', 'pg_temp' AS $$
                DECLARE
                    hay_exito boolean;
                BEGIN
                    IF public.app_ctx_tenant_id() IS DISTINCT FROM NEW."TenantId" THEN
                        RAISE EXCEPTION 'Falta el Tenant TCE firmado.' USING ERRCODE = '42501';
                    END IF;
                    IF NOT EXISTS (SELECT 1 FROM public."AvisosProgramados"
                        WHERE "TenantId" = NEW."TenantId" AND "Id" = NEW."AvisoId"
                            AND "Estado" = 'EnCurso' AND "Intentos" = NEW."Intento")
                        OR EXISTS (SELECT 1 FROM public."EntregasAvisoInbound"
                            WHERE "TenantId" = NEW."TenantId" AND "AvisoId" = NEW."AvisoId" AND "Estado" = 'Pendiente') THEN
                        RETURN NEW;
                    END IF;
                    SELECT EXISTS (SELECT 1 FROM public."EntregasAvisoInbound"
                        WHERE "TenantId" = NEW."TenantId" AND "AvisoId" = NEW."AvisoId" AND "Estado" = 'Entregado')
                        INTO hay_exito;
                    UPDATE public."AvisosProgramados"
                        SET "Estado" = CASE WHEN hay_exito THEN 'Entregado' ELSE 'Descartado' END,
                            "MotivoDescarte" = CASE WHEN NOT hay_exito THEN 'SinDestinatarios' END,
                            "EntregadoEnUtc" = CASE WHEN hay_exito THEN NEW."FinalizadaEnUtc" END,
                            "ReservadoEnUtc" = NULL
                        WHERE "TenantId" = NEW."TenantId" AND "Id" = NEW."AvisoId"
                            AND "Estado" = 'EnCurso' AND "Intentos" = NEW."Intento";
                    RETURN NEW;
                END;
                $$;
                CREATE CONSTRAINT TRIGGER "TR_EntregasAvisoInbound_Cierre" AFTER UPDATE ON public."EntregasAvisoInbound"
                    DEFERRABLE INITIALLY DEFERRED FOR EACH ROW
                    WHEN (NEW."MotivoDescarte" IS DISTINCT FROM 'RevisionCambiada')
                    EXECUTE FUNCTION public.cerrar_aviso_tras_entrega_inbound();

                CREATE FUNCTION public.invalidar_avisos_por_revision_inbound() RETURNS trigger
                    LANGUAGE plpgsql SECURITY INVOKER SET search_path TO 'pg_catalog', 'pg_temp' AS $$
                BEGIN
                    UPDATE public."AvisosProgramados" SET "Estado" = 'Descartado', "MotivoDescarte" = 'RevisionCambiada',
                        "ReservadoEnUtc" = NULL
                        WHERE "TenantId" = NEW."TenantId" AND "ReglaId" = NEW."Id"
                            AND "RevisionProgramada" < NEW."RevisionProgramacion" AND "Estado" IN ('Pendiente', 'EnCurso');
                    UPDATE public."EntregasAvisoInbound" e SET "Estado" = 'Descartado', "MotivoDescarte" = 'RevisionCambiada',
                        "Intento" = a."Intentos", "FinalizadaEnUtc" = statement_timestamp()
                        FROM public."AvisosProgramados" a
                        WHERE a."TenantId" = NEW."TenantId" AND a."ReglaId" = NEW."Id"
                            AND a."MotivoDescarte" = 'RevisionCambiada' AND e."TenantId" = a."TenantId"
                            AND e."AvisoId" = a."Id" AND e."Estado" = 'Pendiente';
                    RETURN NEW;
                END;
                $$;
                CREATE TRIGGER "TR_ReglasAvisoInbound_Invalidar" AFTER UPDATE OF "Revision" ON public."ReglasAvisoInbound"
                    FOR EACH ROW WHEN (OLD."RevisionProgramacion" <> NEW."RevisionProgramacion")
                    EXECUTE FUNCTION public.invalidar_avisos_por_revision_inbound();

                REVOKE ALL ON FUNCTION public.validar_pasada_aviso_inbound(), public.validar_revision_aviso_inbound(),
                    public.validar_entrega_aviso_inbound(), public.validar_cierre_aviso_inbound(),
                    public.validar_gestor_cae_aviso_inbound(), public.invalidar_avisos_por_revision_inbound(),
                    public.bloquear_revision_avisos_inbound(), public.cerrar_aviso_tras_entrega_inbound()
                    FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
                """);
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Los CHECK validan todas las filas bajo bloqueo, también las invisibles por RLS.
            // La reversión falla antes de perder una pasada, una revisión o una entrega.
            migrationBuilder.Sql("""
                LOCK TABLE public."ReglasAvisoInbound", public."GruposDestinoAvisoInbound",
                    public."AvisosProgramados", public."EntregasAvisoInbound" IN ACCESS EXCLUSIVE MODE;
                ALTER TABLE public."EntregasAvisoInbound" ADD CONSTRAINT "CK_Reversion_SinEntregas" CHECK (false);
                ALTER TABLE public."GruposDestinoAvisoInbound" ADD CONSTRAINT "CK_Reversion_SinPasada"
                    CHECK ("UltimaPasadaCompletada" IS NULL AND "PrimeraPasadaIntentada" IS NULL AND "HuellaReglasCompletadas" IS NULL);
                ALTER TABLE public."AvisosProgramados" ADD CONSTRAINT "CK_Reversion_SinRevision"
                    CHECK ("RevisionProgramada" IS NULL AND "MotivoDescarte" IS NULL AND "CentrosOrigen" IS NULL AND "PautaProgramada" IS NULL);
                DROP TRIGGER "TR_ReglasAvisoInbound_Invalidar" ON public."ReglasAvisoInbound";
                DROP TRIGGER "TR_ReglasAvisoInbound_Bloqueo" ON public."ReglasAvisoInbound";
                DROP TRIGGER "TR_AvisosProgramados_Bloqueo" ON public."AvisosProgramados";
                DROP TRIGGER "TR_GruposDestinoAvisoInbound_Pasada" ON public."GruposDestinoAvisoInbound";
                DROP TRIGGER "TR_AvisosProgramados_Cierre" ON public."AvisosProgramados";
                DROP TRIGGER "TR_AvisosProgramados_Revision" ON public."AvisosProgramados";
                DROP TRIGGER "TR_AvisosProgramados_Entrega" ON public."AvisosProgramados";
                CREATE TRIGGER "TR_AvisosProgramados_Entrega" BEFORE INSERT OR UPDATE ON public."AvisosProgramados"
                    FOR EACH ROW EXECUTE FUNCTION public.validar_aviso_programado_inbound();
                """);
            migrationBuilder.DropTable("EntregasAvisoInbound");
            migrationBuilder.Sql("""
                DROP FUNCTION public.invalidar_avisos_por_revision_inbound();
                DROP FUNCTION public.cerrar_aviso_tras_entrega_inbound();
                DROP FUNCTION public.bloquear_revision_avisos_inbound();
                DROP FUNCTION public.validar_cierre_aviso_inbound();
                DROP FUNCTION public.validar_entrega_aviso_inbound();
                DROP FUNCTION public.validar_gestor_cae_aviso_inbound();
                DROP FUNCTION public.validar_revision_aviso_inbound();
                DROP FUNCTION public.validar_pasada_aviso_inbound();
                """);
            migrationBuilder.DropUniqueConstraint("AK_AvisosProgramados_TenantId_Id", "AvisosProgramados");
            migrationBuilder.DropCheckConstraint("CK_AvisosProgramados_Entrega", "AvisosProgramados");
            migrationBuilder.AddCheckConstraint("CK_AvisosProgramados_Entrega", "AvisosProgramados",
                """
                "Intentos" >= 0 AND ("Estado" = 'Pendiente' OR ("Intentos" > 0 AND "Estado" IN ('EnCurso', 'Entregado')))
                AND (("Estado" = 'EnCurso') = ("ReservadoEnUtc" IS NOT NULL))
                AND (("Estado" = 'Entregado') = ("EntregadoEnUtc" IS NOT NULL))
                """.ReplaceLineEndings("\n"));
            migrationBuilder.DropIndex("UX_AvisosProgramados_Ocurrencia", "AvisosProgramados");
            migrationBuilder.CreateIndex("UX_AvisosProgramados_Ocurrencia", "AvisosProgramados",
                new[] { "TenantId", "GrupoDestinoId", "ReglaId", "HechoId", "DiaPrevisto" }, unique: true)
                .Annotation("Npgsql:NullsDistinct", false);
            migrationBuilder.DropColumn("PautaProgramada", "AvisosProgramados");
            migrationBuilder.DropColumn("CentrosOrigen", "AvisosProgramados");
            migrationBuilder.DropColumn("PrimeraPasadaIntentada", "GruposDestinoAvisoInbound");
            migrationBuilder.DropColumn("HuellaReglasCompletadas", "GruposDestinoAvisoInbound");
            migrationBuilder.DropColumn("MotivoDescarte", "AvisosProgramados");
            migrationBuilder.DropColumn("RevisionProgramada", "AvisosProgramados");
            migrationBuilder.DropColumn("UltimaPasadaCompletada", "GruposDestinoAvisoInbound");
        }
    }
}
