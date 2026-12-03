using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>
    /// IN-44, parte 1: un contrato de acceso con varias Empresas contratistas. Crea <c>ParticipacionesContratoAcceso</c>, hija
    /// del contrato por la FK compuesta (TenantId, ContratoAccesoId, ClienteEmpresarialId) contra la clave alternativa nueva
    /// de <c>ContratosAcceso</c>, con RLS <c>FORCE</c>, la política <c>aislamiento_tenant</c> y los permisos de abajo. Rellena
    /// una participación por cada contrato existente, y el disparador <c>TR_ParticipacionesContratoAcceso_SalidaIrreversible</c>
    /// (la Retirada y la Anulada son terminales, y solo se anula antes del alta). Es aditiva: <c>ContratosAcceso.EmpresaContratistaId</c> se queda, y la
    /// ranura anterior sigue funcionando sin conocer la tabla nueva.
    /// </summary>
    public partial class AnadeParticipacionesContratoAcceso : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddUniqueConstraint(
                name: "AK_ContratosAcceso_TenantId_Id_ClienteEmpresarialId",
                table: "ContratosAcceso",
                columns: new[] { "TenantId", "Id", "ClienteEmpresarialId" });

            migrationBuilder.CreateTable(
                name: "ParticipacionesContratoAcceso",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ContratoAccesoId = table.Column<Guid>(type: "uuid", nullable: false),
                    ClienteEmpresarialId = table.Column<Guid>(type: "uuid", nullable: false),
                    EmpresaContratistaId = table.Column<Guid>(type: "uuid", nullable: false),
                    Estado = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    FechaAlta = table.Column<DateOnly>(type: "date", nullable: false),
                    FechaRetirada = table.Column<DateOnly>(type: "date", nullable: true),
                    RetiradaPorUsuarioId = table.Column<Guid>(type: "uuid", nullable: true),
                    RetiradaEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    Version = table.Column<Guid>(type: "uuid", nullable: false),
                    CreadoEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    EstaEliminado = table.Column<bool>(type: "boolean", nullable: false),
                    EliminadoEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    EliminadoPorUsuarioId = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ParticipacionesContratoAcceso", x => x.Id);
                    table.CheckConstraint("CK_ParticipacionesContratoAcceso_ContratistaDistintaDelCliente", "\"ClienteEmpresarialId\" <> \"EmpresaContratistaId\"");
                    table.CheckConstraint("CK_ParticipacionesContratoAcceso_Estado", "\"Estado\" IN ('Activa', 'Retirada', 'Anulada')");
                    table.CheckConstraint("CK_ParticipacionesContratoAcceso_RetiradaCoherente", "(\"Estado\" = 'Retirada') = (\"FechaRetirada\" IS NOT NULL) AND (\"Estado\" = 'Activa') = (\"RetiradaPorUsuarioId\" IS NULL) AND (\"Estado\" = 'Activa') = (\"RetiradaEnUtc\" IS NULL)");
                    table.CheckConstraint("CK_ParticipacionesContratoAcceso_RetiradaNoAnteriorAlAlta", "\"FechaRetirada\" IS NULL OR \"FechaRetirada\" >= \"FechaAlta\"");
                    table.ForeignKey(
                        name: "FK_ParticipacionesContratoAcceso_ContratosAcceso_TenantId_Cont~",
                        columns: x => new { x.TenantId, x.ContratoAccesoId, x.ClienteEmpresarialId },
                        principalTable: "ContratosAcceso",
                        principalColumns: new[] { "TenantId", "Id", "ClienteEmpresarialId" },
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_ParticipacionesContratoAcceso_Empresas_TenantId_EmpresaCont~",
                        columns: x => new { x.TenantId, x.EmpresaContratistaId },
                        principalTable: "Empresas",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ParticipacionesContratoAcceso_TenantId_ContratoAccesoId_Cli~",
                table: "ParticipacionesContratoAcceso",
                columns: new[] { "TenantId", "ContratoAccesoId", "ClienteEmpresarialId" });

            migrationBuilder.CreateIndex(
                name: "IX_ParticipacionesContratoAcceso_TenantId_EmpresaContratistaId",
                table: "ParticipacionesContratoAcceso",
                columns: new[] { "TenantId", "EmpresaContratistaId" });

            migrationBuilder.CreateIndex(
                name: "UX_ParticipacionesContratoAcceso_ContratistaActiva",
                table: "ParticipacionesContratoAcceso",
                columns: new[] { "TenantId", "ContratoAccesoId", "EmpresaContratistaId" },
                unique: true,
                filter: "\"Estado\" = 'Activa' AND NOT \"EstaEliminado\"");

            // RLS con el patrón de HistorialVigenciaContratos y PlantillasCredencial. El runtime lee, da de alta y solo
            // actualiza las columnas de la retirada (y Version, por la concurrencia optimista). No tiene DELETE: una Empresa
            // contratista que sale se retira y conserva su historial. Tampoco puede cambiar la Empresa, el alta ni la baja
            // lógica. Soporte lee dentro de su Tenant, como el contrato. Aprovisionamiento no la toca.
            migrationBuilder.Sql("""
                ALTER TABLE public."ParticipacionesContratoAcceso" ENABLE ROW LEVEL SECURITY;
                ALTER TABLE ONLY public."ParticipacionesContratoAcceso" FORCE ROW LEVEL SECURITY;
                CREATE POLICY aislamiento_tenant ON public."ParticipacionesContratoAcceso"
                    USING ("TenantId" = (SELECT public.app_ctx_tenant_id()))
                    WITH CHECK ("TenantId" = (SELECT public.app_ctx_tenant_id()));
                REVOKE ALL ON TABLE public."ParticipacionesContratoAcceso" FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
                GRANT SELECT, INSERT ON TABLE public."ParticipacionesContratoAcceso" TO cae_app_runtime;
                GRANT UPDATE ("Estado", "FechaRetirada", "RetiradaPorUsuarioId", "RetiradaEnUtc", "Version")
                    ON TABLE public."ParticipacionesContratoAcceso" TO cae_app_runtime;
                GRANT SELECT ON TABLE public."ParticipacionesContratoAcceso" TO cae_app_soporte;
                """);

            // La salida es irreversible y la anulación solo vale antes del alta (DECISION_LOG 2026-11-25), también por SQL
            // directo: con el UPDATE de las columnas de la salida, el runtime podría devolver una Retirada o una Anulada a
            // Activa, cambiar la fecha o el autor de una salida ya escrita, o pasar a Anulada una participación ya empezada
            // (o una Retirada) y borrar así su historial de presencia, porque el CHECK RetiradaCoherente admite la Anulada sin
            // fecha de retirada. El disparador lo rechaza para cualquier rol, con el patrón de
            // TR_ContratosAcceso_CierreIrreversible: plpgsql sin SECURITY DEFINER y con el search_path fijado. «Hoy» es el día
            // de negocio de Europe/Madrid, el mismo de DiaDeNegocio y de la lectura entre Tenants, y no CURRENT_DATE, que
            // depende de la zona horaria de la sesión. Version sigue libre: la concurrencia optimista la renueva sin más.
            // Residual declarado: el dominio decide con el ahoraUtc que recibe y el disparador con el now() de la transacción;
            // una anulación pedida segundos antes de la medianoche de Madrid y guardada después la rechaza la base (falla
            // cerrado, nunca concede lo que el dominio niega). El comando de la parte 2 de IN-44 traducirá este rechazo.
            migrationBuilder.Sql("""
                CREATE FUNCTION public.participacion_contrato_acceso_salida_irreversible() RETURNS trigger
                    LANGUAGE plpgsql
                    SET search_path TO 'pg_catalog', 'pg_temp'
                    AS $$
                BEGIN
                    IF OLD."Estado" <> 'Activa'
                       AND (NEW."Estado" IS DISTINCT FROM OLD."Estado"
                            OR NEW."FechaRetirada" IS DISTINCT FROM OLD."FechaRetirada"
                            OR NEW."RetiradaPorUsuarioId" IS DISTINCT FROM OLD."RetiradaPorUsuarioId"
                            OR NEW."RetiradaEnUtc" IS DISTINCT FROM OLD."RetiradaEnUtc") THEN
                        RAISE EXCEPTION 'La participación % ya salió del contrato de acceso (%): ni su estado ni su salida cambian.', OLD."Id", OLD."Estado"
                            USING ERRCODE = 'check_violation', CONSTRAINT = 'TR_ParticipacionesContratoAcceso_SalidaIrreversible';
                    END IF;
                    IF OLD."Estado" = 'Activa' AND NEW."Estado" = 'Anulada'
                       AND OLD."FechaAlta" <= (pg_catalog.now() AT TIME ZONE 'Europe/Madrid')::date THEN
                        RAISE EXCEPTION 'La participación % ya ha empezado en el contrato de acceso: se retira, no se anula.', OLD."Id"
                            USING ERRCODE = 'check_violation', CONSTRAINT = 'TR_ParticipacionesContratoAcceso_SalidaIrreversible';
                    END IF;
                    RETURN NEW;
                END;
                $$;

                CREATE TRIGGER "TR_ParticipacionesContratoAcceso_SalidaIrreversible" BEFORE UPDATE ON public."ParticipacionesContratoAcceso"
                    FOR EACH ROW
                    EXECUTE FUNCTION public.participacion_contrato_acceso_salida_irreversible();
                """);

            // Relleno: una participación activa por cada contrato existente, también los eliminados y los ya cerrados, con
            // la Empresa contratista del contrato y el alta en su inicio. Son filas de todos los Tenants bajo FORCE ROW LEVEL
            // SECURITY: sin la guarda, un migrador que no salte la RLS no vería ninguna y la migración pasaría sin relleno.
            // Es idempotente (NOT EXISTS), para que la parte 2 de IN-44 pueda repetirlo antes de que algún lector dependa de
            // las participaciones: durante el relevo azul/verde, la ranura anterior sigue dando de alta contratos sin ellas.
            migrationBuilder.Sql("""
                DO $$
                BEGIN
                    IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                        RAISE EXCEPTION 'AnadeParticipacionesContratoAcceso necesita un migrador superusuario o con BYPASSRLS';
                    END IF;
                END
                $$;

                INSERT INTO public."ParticipacionesContratoAcceso"
                    ("Id", "TenantId", "ContratoAccesoId", "ClienteEmpresarialId", "EmpresaContratistaId", "Estado", "FechaAlta",
                     "Version", "CreadoEnUtc", "EstaEliminado")
                SELECT uuidv7(), c."TenantId", c."Id", c."ClienteEmpresarialId", c."EmpresaContratistaId", 'Activa',
                       c."FechaInicio", uuidv7(), c."CreadoEnUtc", false
                  FROM public."ContratosAcceso" c
                 WHERE NOT EXISTS (
                       SELECT 1 FROM public."ParticipacionesContratoAcceso" p
                        WHERE p."TenantId" = c."TenantId" AND p."ContratoAccesoId" = c."Id");
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // DropTable se lleva el disparador; la función se quita aparte.
            migrationBuilder.DropTable(
                name: "ParticipacionesContratoAcceso");

            migrationBuilder.Sql("DROP FUNCTION public.participacion_contrato_acceso_salida_irreversible();");

            migrationBuilder.DropUniqueConstraint(
                name: "AK_ContratosAcceso_TenantId_Id_ClienteEmpresarialId",
                table: "ContratosAcceso");
        }
    }
}
