using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <inheritdoc />
    public partial class CuestionariosInduccionCentro : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "CuestionariosInduccionCentro",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    VersionInformacionId = table.Column<Guid>(type: "uuid", nullable: false),
                    Revision = table.Column<int>(type: "integer", nullable: false),
                    AnteriorId = table.Column<Guid>(type: "uuid", nullable: true),
                    NotaMinimaPorcentaje = table.Column<int>(type: "integer", nullable: false),
                    ConfiguradoPorUsuarioId = table.Column<Guid>(type: "uuid", nullable: false),
                    ConfiguradoEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Preguntas = table.Column<string>(type: "jsonb", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CuestionariosInduccionCentro", x => x.Id);
                    table.CheckConstraint("CK_CuestionarioInduccion_Nota", "\"NotaMinimaPorcentaje\" BETWEEN 1 AND 100");
                    table.CheckConstraint("CK_CuestionarioInduccion_Preguntas", "jsonb_typeof(\"Preguntas\") = 'array' AND jsonb_array_length(\"Preguntas\") BETWEEN 1 AND 100");
                    table.CheckConstraint("CK_CuestionarioInduccion_Revision", "\"Revision\" > 0 AND (\"Revision\" = 1) = (\"AnteriorId\" IS NULL)");
                    table.ForeignKey(
                        name: "FK_CuestionariosInduccionCentro_VersionesInformacionCentro_Ten~",
                        columns: x => new { x.TenantId, x.VersionInformacionId },
                        principalTable: "VersionesInformacionCentro",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "UX_CuestionarioInduccion_Revision",
                table: "CuestionariosInduccionCentro",
                columns: new[] { "TenantId", "VersionInformacionId", "Revision" },
                unique: true);

            migrationBuilder.Sql("""
                ALTER TABLE public."CuestionariosInduccionCentro" ENABLE ROW LEVEL SECURITY;
                ALTER TABLE public."CuestionariosInduccionCentro" FORCE ROW LEVEL SECURITY;
                CREATE POLICY aislamiento_tenant ON public."CuestionariosInduccionCentro"
                    USING ("TenantId" = (SELECT public.app_ctx_tenant_id()))
                    WITH CHECK ("TenantId" = (SELECT public.app_ctx_tenant_id())
                        AND "ConfiguradoPorUsuarioId" = (SELECT public.app_ctx_usuario_id()));
                REVOKE ALL ON TABLE public."CuestionariosInduccionCentro"
                    FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
                GRANT SELECT, INSERT ON TABLE public."CuestionariosInduccionCentro" TO cae_app_runtime;

                CREATE FUNCTION public.app_proteger_cuestionario_induccion() RETURNS trigger
                LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp AS $guardia$
                DECLARE
                    pregunta jsonb;
                    opcion jsonb;
                BEGIN
                    IF NOT coalesce(public.app_ctx_valido(), false)
                       OR NEW."TenantId" IS DISTINCT FROM public.app_ctx_tenant_id()
                       OR NEW."ConfiguradoPorUsuarioId" IS DISTINCT FROM public.app_ctx_usuario_id()
                       OR NOT isfinite(NEW."ConfiguradoEnUtc")
                       OR NEW."ConfiguradoEnUtc" > clock_timestamp()
                       OR NOT EXISTS (
                           SELECT 1 FROM public."VersionesInformacionCentro" v
                           JOIN public."DocumentosInformacionCentro" d ON (d."TenantId", d."Id") = (v."TenantId", v."DocumentoId")
                           JOIN public."Centros" c ON (c."TenantId", c."Id") = (d."TenantId", d."CentroId")
                           WHERE v."TenantId" = NEW."TenantId" AND v."Id" = NEW."VersionInformacionId"
                             AND v."Estado" = 'Publicada' AND v."PublicadaEnUtc" <= NEW."ConfiguradoEnUtc"
                             AND NOT d."EstaEliminado" AND NOT c."EstaEliminado"
                           FOR SHARE OF c, d, v)
                       OR (NEW."Revision" > 1 AND NOT EXISTS (
                           SELECT 1 FROM public."CuestionariosInduccionCentro" a
                           WHERE a."TenantId" = NEW."TenantId" AND a."VersionInformacionId" = NEW."VersionInformacionId"
                             AND a."Revision" = NEW."Revision" - 1 AND a."Id" = NEW."AnteriorId"
                             AND a."ConfiguradoEnUtc" <= NEW."ConfiguradoEnUtc")) THEN
                        RAISE EXCEPTION 'Revisa la versión de la información del Centro y el cuestionario.'
                            USING ERRCODE = '23514', CONSTRAINT = 'CK_CuestionarioInduccion_Vigencia';
                    END IF;

                    IF jsonb_typeof(NEW."Preguntas") <> 'array' OR jsonb_array_length(NEW."Preguntas") NOT BETWEEN 1 AND 100 THEN
                        RAISE EXCEPTION 'Cuestionario inválido.' USING ERRCODE = '23514', CONSTRAINT = 'CK_CuestionarioInduccion_Preguntas';
                    END IF;
                    FOR pregunta IN SELECT value FROM jsonb_array_elements(NEW."Preguntas") LOOP
                        IF jsonb_typeof(pregunta) IS DISTINCT FROM 'object'
                           OR jsonb_typeof(pregunta->'Enunciado') IS DISTINCT FROM 'string'
                           OR length(btrim(pregunta->>'Enunciado')) NOT BETWEEN 1 AND 600
                           OR (pregunta->>'Enunciado') ~ '[[:cntrl:]]'
                           OR jsonb_typeof(pregunta->'Opciones') IS DISTINCT FROM 'array'
                           OR jsonb_array_length(pregunta->'Opciones') NOT BETWEEN 2 AND 10
                           OR jsonb_typeof(pregunta->'RespuestaCorrecta') IS DISTINCT FROM 'number'
                           OR (pregunta->>'RespuestaCorrecta') !~ '^[0-9]$'
                           OR (pregunta->>'RespuestaCorrecta')::integer >= jsonb_array_length(pregunta->'Opciones')
                           OR (pregunta - 'Enunciado' - 'Opciones' - 'RespuestaCorrecta') <> '{}'::jsonb
                           OR EXISTS (SELECT 1 FROM jsonb_array_elements_text(pregunta->'Opciones') o
                                      GROUP BY lower(btrim(o)) HAVING count(*) > 1) THEN
                            RAISE EXCEPTION 'Pregunta inválida.' USING ERRCODE = '23514', CONSTRAINT = 'CK_CuestionarioInduccion_Preguntas';
                        END IF;
                        FOR opcion IN SELECT value FROM jsonb_array_elements(pregunta->'Opciones') LOOP
                            IF jsonb_typeof(opcion) <> 'string' OR length(btrim(opcion #>> '{}')) NOT BETWEEN 1 AND 300
                               OR (opcion #>> '{}') ~ '[[:cntrl:]]' THEN
                                RAISE EXCEPTION 'Opción inválida.' USING ERRCODE = '23514', CONSTRAINT = 'CK_CuestionarioInduccion_Preguntas';
                            END IF;
                        END LOOP;
                    END LOOP;
                    IF EXISTS (SELECT 1 FROM jsonb_array_elements(NEW."Preguntas") p
                               GROUP BY lower(btrim(p->>'Enunciado')) HAVING count(*) > 1) THEN
                        RAISE EXCEPTION 'Pregunta repetida.' USING ERRCODE = '23514', CONSTRAINT = 'CK_CuestionarioInduccion_Preguntas';
                    END IF;
                    RETURN NEW;
                END
                $guardia$;
                REVOKE ALL ON FUNCTION public.app_proteger_cuestionario_induccion() FROM PUBLIC;
                CREATE TRIGGER "TR_CuestionarioInduccion_Vigencia" BEFORE INSERT
                    ON public."CuestionariosInduccionCentro"
                    FOR EACH ROW EXECUTE FUNCTION public.app_proteger_cuestionario_induccion();
                """.ReplaceLineEndings("\n"));
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $aislamiento$
                BEGIN
                    IF current_setting('transaction_isolation') <> 'read committed' THEN
                        RAISE EXCEPTION 'La reversión requiere READ COMMITTED.' USING ERRCODE = '25000';
                    END IF;
                END
                $aislamiento$;
                LOCK TABLE public."CuestionariosInduccionCentro" IN ACCESS EXCLUSIVE MODE;
                ALTER TABLE public."CuestionariosInduccionCentro" NO FORCE ROW LEVEL SECURITY;
                DO $migracion$
                BEGIN
                    IF pg_catalog.row_security_active('public."CuestionariosInduccionCentro"'::regclass)
                       OR EXISTS (SELECT 1 FROM public."CuestionariosInduccionCentro") THEN
                        RAISE EXCEPTION 'No se puede descartar el historial de cuestionarios de inducción.'
                            USING ERRCODE = '23514', CONSTRAINT = 'CK_CuestionarioInduccion_ReversionConHistorial';
                    END IF;
                END
                $migracion$;
                DROP TRIGGER "TR_CuestionarioInduccion_Vigencia" ON public."CuestionariosInduccionCentro";
                DROP FUNCTION public.app_proteger_cuestionario_induccion();
                """.ReplaceLineEndings("\n"));

            migrationBuilder.DropTable(
                name: "CuestionariosInduccionCentro");
        }
    }
}
