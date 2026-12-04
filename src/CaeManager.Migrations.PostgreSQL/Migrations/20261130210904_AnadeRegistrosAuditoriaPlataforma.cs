using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <inheritdoc />
    public partial class AnadeRegistrosAuditoriaPlataforma : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "RegistrosAuditoriaPlataforma",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    FechaUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ActorUsuarioId = table.Column<Guid>(type: "uuid", nullable: false),
                    Accion = table.Column<string>(type: "character varying(60)", maxLength: 60, nullable: false),
                    Motivo = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    SegundoFactorVerificado = table.Column<bool>(type: "boolean", nullable: false),
                    TenantObjetivoId = table.Column<Guid>(type: "uuid", nullable: true),
                    Detalle = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RegistrosAuditoriaPlataforma", x => x.Id);
                    table.CheckConstraint("CK_RegistrosAuditoriaPlataforma_Accion", "\"Accion\" IN ('RotacionClaveFirmaCredenciales', 'RotacionEmergenciaClaveFirmaCredenciales')");
                    table.CheckConstraint("CK_RegistrosAuditoriaPlataforma_MotivoInformado", "\"Motivo\" ~ '[^[:space:]]'");
                });

            migrationBuilder.CreateIndex(
                name: "IX_RegistrosAuditoriaPlataforma_Accion_FechaUtc",
                table: "RegistrosAuditoriaPlataforma",
                columns: new[] { "Accion", "FechaUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_RegistrosAuditoriaPlataforma_ActorUsuarioId_FechaUtc",
                table: "RegistrosAuditoriaPlataforma",
                columns: new[] { "ActorUsuarioId", "FechaUtc" });

            // Auditoría de plataforma (DECISION_LOG 2026-11-25, O0-2): una fila por acción de un Actor de
            // Plataforma TALVEG sobre la plataforma misma; la primera consumidora será la rotación de la clave
            // de firma de credenciales, que no entra en esta migración.
            //
            // Plano de Plataforma, sin TenantId, con el régimen de IncidentesSeguridadSospechados y
            // EnviosAvisoIncidenteSeguridad: RLS + FORCE y la política de lectura actor_de_plataforma_lee
            // (concesión AdminPlataforma global vigente sobre app_ctx_usuario_id(), la identidad del contexto
            // RLS firmado). Como quien escribe es el propio Actor de Plataforma TALVEG, y no cualquier usuario,
            // el alta va por EF con una política de INSERT, como OrdenMenuLateral y AvisosCambioSubencargado, y
            // no por una función SECURITY DEFINER: actor_de_plataforma_registra exige la misma concesión global
            // y que ActorUsuarioId sea la identidad del contexto firmado (el Actor real, nunca otro). La fecha
            // queda en la ventana de cinco minutos alrededor de now() de VigenciaProductoContratadoNuncaFutura:
            // el rastro no admite filas antedatadas ni postdatadas.
            //
            // Append-only por las dos capas: ninguna política de UPDATE ni de DELETE, y cae_app_runtime solo con
            // SELECT e INSERT. REVOKE ALL primero porque la línea base concede por defecto SELECT, INSERT,
            // UPDATE y DELETE al runtime y SELECT a cae_app_soporte en las tablas nuevas; soporte y
            // aprovisionamiento se quedan sin nada.
            migrationBuilder.Sql(
                """
                ALTER TABLE public."RegistrosAuditoriaPlataforma" ENABLE ROW LEVEL SECURITY;
                ALTER TABLE ONLY public."RegistrosAuditoriaPlataforma" FORCE ROW LEVEL SECURITY;
                CREATE POLICY actor_de_plataforma_lee ON public."RegistrosAuditoriaPlataforma"
                    FOR SELECT TO cae_app_runtime
                    USING ((SELECT public.app_es_admin_plataforma_global((SELECT public.app_ctx_usuario_id()))));
                CREATE POLICY actor_de_plataforma_registra ON public."RegistrosAuditoriaPlataforma"
                    FOR INSERT TO cae_app_runtime
                    WITH CHECK ((SELECT public.app_es_admin_plataforma_global((SELECT public.app_ctx_usuario_id())))
                                AND "ActorUsuarioId" = (SELECT public.app_ctx_usuario_id())
                                AND "FechaUtc" >= now() - interval '5 minutes'
                                AND "FechaUtc" <= now() + interval '5 minutes');
                REVOKE ALL ON TABLE public."RegistrosAuditoriaPlataforma" FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
                GRANT SELECT, INSERT ON TABLE public."RegistrosAuditoriaPlataforma" TO cae_app_runtime;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Es el rastro de lo que hizo la plataforma: revertir no lo descarta en silencio.
            // El bloqueo exclusivo va antes de la comprobación y dura hasta el DROP (misma
            // transacción de migración): así una inserción concurrente aún sin confirmar no
            // puede colarse entre el IF EXISTS y el DROP TABLE.
            migrationBuilder.Sql(
                """
                LOCK TABLE public."RegistrosAuditoriaPlataforma" IN ACCESS EXCLUSIVE MODE;
                DO $evidencia$ BEGIN
                  IF EXISTS (SELECT 1 FROM public."RegistrosAuditoriaPlataforma") THEN
                    RAISE EXCEPTION 'No se puede eliminar la auditoría de plataforma con filas registradas';
                  END IF;
                END $evidencia$;
                """);

            migrationBuilder.DropTable(
                name: "RegistrosAuditoriaPlataforma");
        }
    }
}
