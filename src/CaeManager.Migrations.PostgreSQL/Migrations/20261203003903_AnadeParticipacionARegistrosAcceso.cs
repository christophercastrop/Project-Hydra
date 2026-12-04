using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>
    /// IN-44, parte 2b2: el registro de accesos cita la participación que lo ampara. Añade
    /// <c>RegistrosAcceso.ParticipacionContratoAccesoId</c> y cambia la coherencia del lugar: la FK del contrato ya solo fija
    /// su Centro, y una FK nueva hacia la participación fija el contrato y la Empresa contratista. Hasta ahora la FK obligaba
    /// a que la Empresa contratista del registro fuera la de la columna de compatibilidad
    /// <c>ContratosAcceso.EmpresaContratistaId</c>, así que un Trabajador de otra participación no podía registrar entrada.
    /// <para>
    /// Ninguna fila queda sin participación. El disparador <c>TR_RegistrosAcceso_Participacion</c> rellena la columna en todo
    /// INSERT que llegue sin ella (la ranura anterior del relevo azul/verde y el dominio actual, que aún no la escribe) o lo
    /// rechaza si esa Empresa contratista no participa en el contrato. Las filas existentes se rellenan aquí.
    /// </para>
    /// <para>
    /// SECURITY: <c>RegistrosAcceso</c> es de solo inserción y <c>registro_acceso_solo_insercion</c> rechaza todo UPDATE, de
    /// cualquier rol. El relleno lo desactiva y lo vuelve a activar dentro de la transacción de esta migración, que desde su
    /// primer cambio de esquema tiene la tabla bloqueada en exclusiva: nadie más escribe mientras está desactivado, y el
    /// disparador queda igual que estaba. El relleno solo escribe la columna nueva. No se añade ninguna excepción permanente,
    /// no cambia la RLS (FORCE y <c>aislamiento_tenant</c>) ni los privilegios: el runtime sigue con SELECT e INSERT.
    /// </para>
    /// <para>
    /// Compatibilidad: la ranura anterior no nombra la columna y sigue insertando con la Empresa contratista del contrato,
    /// cuya participación existe desde la parte 1. El Down vuelve a exigir la Empresa contratista de la columna de
    /// compatibilidad: falla si ya hay registros de otra participación, y entonces no se deshace sin decidir qué pasa con
    /// ellos.
    /// </para>
    /// <para>
    /// Precondición de despliegue, la misma de <c>RepiteRellenoParticipacionesContratoAcceso</c>: la parte 1 ya está
    /// desplegada y su ranura anterior retirada. Una ranura anterior a la parte 1 que siguiera viva daría de alta contratos
    /// sin participación después del relleno, y en ellos el disparador rechazaría todo registro de entrada o de salida. Por
    /// lo mismo, el relleno aborta la migración entera si queda un registro cuya Empresa contratista no tiene participación
    /// no anulada en su contrato (ningún comando produce ese dato): se corrige el dato y se vuelve a aplicar.
    /// </para>
    /// <para>
    /// Residuales: (1) <c>ContratosAcceso.EmpresaContratistaId</c> ya no queda congelada por la FK en un contrato con
    /// registros; ningún comando la cambia y ningún lector de registros deduce nada de ella, pero el runtime tiene UPDATE de
    /// la tabla desde antes (el mismo residual de la parte 2b1). (2) El disparador no bloquea la participación que elige:
    /// una anulación simultánea podría dejar una fila que cita una participación recién anulada. Tampoco rechaza cuando la
    /// única participación no anulada todavía no ha empezado: la cita, y esa participación aún se puede anular después.
    /// Hoy ningún comando anula ni da de alta participaciones con fecha futura, y la aptitud exige el contrato vigente;
    /// el comando que lo haga y la parte 2c (que escribirá la participación desde el dominio) tienen que cerrarlo.
    /// (3) Hasta la parte 2c, la auditoría del alta de un registro guarda la participación a null: el interceptor serializa
    /// la entidad antes de que el disparador rellene la columna. La fila de <c>RegistrosAcceso</c> sí la cita.
    /// </para>
    /// </summary>
    public partial class AnadeParticipacionARegistrosAcceso : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_RegistrosAcceso_ContratosAcceso_TenantId_ContratoAccesoId_C~",
                table: "RegistrosAcceso");

            migrationBuilder.DropIndex(
                name: "IX_RegistrosAcceso_TenantId_ContratoAccesoId_CentroId_EmpresaC~",
                table: "RegistrosAcceso");

            migrationBuilder.DropUniqueConstraint(
                name: "AK_ContratosAcceso_TenantId_Id_CentroId_EmpresaContratistaId",
                table: "ContratosAcceso");

            migrationBuilder.AddColumn<Guid>(
                name: "ParticipacionContratoAccesoId",
                table: "RegistrosAcceso",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddUniqueConstraint(
                name: "AK_ParticipacionesContratoAcceso_TenantId_Id_ContratoAccesoId_~",
                table: "ParticipacionesContratoAcceso",
                columns: new[] { "TenantId", "Id", "ContratoAccesoId", "EmpresaContratistaId" });

            migrationBuilder.AddUniqueConstraint(
                name: "AK_ContratosAcceso_TenantId_Id_CentroId",
                table: "ContratosAcceso",
                columns: new[] { "TenantId", "Id", "CentroId" });

            migrationBuilder.CreateIndex(
                name: "IX_RegistrosAcceso_TenantId_ContratoAccesoId_CentroId",
                table: "RegistrosAcceso",
                columns: new[] { "TenantId", "ContratoAccesoId", "CentroId" });

            migrationBuilder.CreateIndex(
                name: "IX_RegistrosAcceso_TenantId_ParticipacionContratoAccesoId_Cont~",
                table: "RegistrosAcceso",
                columns: new[] { "TenantId", "ParticipacionContratoAccesoId", "ContratoAccesoId", "EmpresaContratistaId" });

            // Relleno de las filas existentes, antes de crear la FK hacia la participación para que la valide de una vez.
            // Primero repite el relleno idempotente de participaciones de la parte 1 (un contrato dado de alta por una ranura
            // anterior a ella no tendría ninguna). A cada registro le toca la participación de su contrato y su Empresa
            // contratista que ya había empezado el día del registro (día de negocio de Europe/Madrid), la más reciente; si
            // ninguna había empezado, la activa no eliminada y, si no, la más reciente. Las anuladas no cuentan: no estuvieron ningún día. Hoy cada
            // contrato tiene una sola participación por Empresa contratista, porque ningún comando añade ni retira. Es el
            // mismo orden que usa el disparador con cada fila nueva: empezada, después activa, después la más reciente.
            // SECURITY: son filas de todos los Tenants bajo FORCE ROW LEVEL SECURITY; sin la guarda, un migrador que no
            // salte la RLS no vería ninguna. Al final se comprueba que no queda ninguna fila sin participación.
            migrationBuilder.Sql("""
                DO $$
                BEGIN
                    IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                        RAISE EXCEPTION 'AnadeParticipacionARegistrosAcceso necesita un migrador superusuario o con BYPASSRLS';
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

                ALTER TABLE public."RegistrosAcceso" DISABLE TRIGGER registro_acceso_solo_insercion;

                UPDATE public."RegistrosAcceso" r
                   SET "ParticipacionContratoAccesoId" = (
                       SELECT p."Id"
                         FROM public."ParticipacionesContratoAcceso" p
                        WHERE p."TenantId" = r."TenantId" AND p."ContratoAccesoId" = r."ContratoAccesoId"
                          AND p."EmpresaContratistaId" = r."EmpresaContratistaId" AND p."Estado" <> 'Anulada'
                        ORDER BY (p."FechaAlta" <= (r."OcurridoEnUtc" AT TIME ZONE 'Europe/Madrid')::date) DESC,
                                 (p."Estado" = 'Activa' AND NOT p."EstaEliminado") DESC, p."FechaAlta" DESC, p."Id"
                        LIMIT 1)
                 WHERE r."ParticipacionContratoAccesoId" IS NULL;

                ALTER TABLE public."RegistrosAcceso" ENABLE TRIGGER registro_acceso_solo_insercion;

                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM public."RegistrosAcceso" WHERE "ParticipacionContratoAccesoId" IS NULL) THEN
                        RAISE EXCEPTION 'AnadeParticipacionARegistrosAcceso: quedan registros de acceso sin participación';
                    END IF;
                    IF EXISTS (SELECT 1 FROM pg_trigger
                                WHERE tgrelid = 'public."RegistrosAcceso"'::regclass
                                  AND tgname = 'registro_acceso_solo_insercion' AND tgenabled <> 'O') THEN
                        RAISE EXCEPTION 'AnadeParticipacionARegistrosAcceso: registro_acceso_solo_insercion no ha quedado activo';
                    END IF;
                END
                $$;
                """);

            migrationBuilder.AddCheckConstraint(
                name: "CK_RegistrosAcceso_ConParticipacion",
                table: "RegistrosAcceso",
                sql: "\"ParticipacionContratoAccesoId\" IS NOT NULL");

            migrationBuilder.AddForeignKey(
                name: "FK_RegistrosAcceso_ContratosAcceso_TenantId_ContratoAccesoId_C~",
                table: "RegistrosAcceso",
                columns: new[] { "TenantId", "ContratoAccesoId", "CentroId" },
                principalTable: "ContratosAcceso",
                principalColumns: new[] { "TenantId", "Id", "CentroId" },
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_RegistrosAcceso_ParticipacionContratoAcceso",
                table: "RegistrosAcceso",
                columns: new[] { "TenantId", "ParticipacionContratoAccesoId", "ContratoAccesoId", "EmpresaContratistaId" },
                principalTable: "ParticipacionesContratoAcceso",
                principalColumns: new[] { "TenantId", "Id", "ContratoAccesoId", "EmpresaContratistaId" },
                onDelete: ReferentialAction.Restrict);

            // TR_RegistrosAcceso_Participacion (BEFORE INSERT, para cualquier rol; plpgsql sin SECURITY DEFINER y con el
            // search_path fijado: lee las participaciones con los permisos y la RLS de quien inserta, dentro de su Tenant).
            // Sin participación, pone la de esa Empresa contratista en ese contrato que ya había empezado el día del
            // registro (día de negocio de Europe/Madrid): la activa y, si ya salió, la más reciente (D-4 admite la salida
            // de quien ya no está autorizado). Una activa con alta futura no va antes que la que ya había empezado: todavía
            // se puede anular, y la fila no se corrige. Si ninguna había empezado, pone igualmente la activa no eliminada y, si no, la más reciente (residual
            // 2 del resumen). Si no hay ninguna participación no anulada, o si la que llega escrita está
            // anulada, rechaza con el código y el nombre de la FK: es la misma regla, que la FK sola no puede imponer con
            // la columna en NULL. Una participación escrita que no sea de ese contrato y esa Empresa la rechaza la FK.
            migrationBuilder.Sql("""
                CREATE FUNCTION public.registro_acceso_participacion() RETURNS trigger
                    LANGUAGE plpgsql
                    SET search_path TO 'pg_catalog', 'pg_temp'
                    AS $$
                BEGIN
                    IF NEW."ParticipacionContratoAccesoId" IS NULL THEN
                        SELECT p."Id" INTO NEW."ParticipacionContratoAccesoId"
                          FROM public."ParticipacionesContratoAcceso" p
                         WHERE p."TenantId" = NEW."TenantId" AND p."ContratoAccesoId" = NEW."ContratoAccesoId"
                           AND p."EmpresaContratistaId" = NEW."EmpresaContratistaId" AND p."Estado" <> 'Anulada'
                         ORDER BY (p."FechaAlta" <= (NEW."OcurridoEnUtc" AT TIME ZONE 'Europe/Madrid')::date) DESC,
                                  (p."Estado" = 'Activa' AND NOT p."EstaEliminado") DESC, p."FechaAlta" DESC, p."Id"
                         LIMIT 1;
                        IF NEW."ParticipacionContratoAccesoId" IS NULL THEN
                            RAISE EXCEPTION 'La Empresa contratista % no participa en el contrato de acceso %.', NEW."EmpresaContratistaId", NEW."ContratoAccesoId"
                                USING ERRCODE = 'foreign_key_violation', CONSTRAINT = 'FK_RegistrosAcceso_ParticipacionContratoAcceso';
                        END IF;
                    ELSIF EXISTS (SELECT 1 FROM public."ParticipacionesContratoAcceso" p
                                   WHERE p."TenantId" = NEW."TenantId" AND p."Id" = NEW."ParticipacionContratoAccesoId"
                                     AND p."Estado" = 'Anulada') THEN
                        RAISE EXCEPTION 'La participación % está anulada: no ampara ningún registro de acceso.', NEW."ParticipacionContratoAccesoId"
                            USING ERRCODE = 'foreign_key_violation', CONSTRAINT = 'FK_RegistrosAcceso_ParticipacionContratoAcceso';
                    END IF;
                    RETURN NEW;
                END;
                $$;
                REVOKE ALL ON FUNCTION public.registro_acceso_participacion() FROM PUBLIC;

                CREATE TRIGGER "TR_RegistrosAcceso_Participacion"
                    BEFORE INSERT ON public."RegistrosAcceso"
                    FOR EACH ROW
                    EXECUTE FUNCTION public.registro_acceso_participacion();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP TRIGGER "TR_RegistrosAcceso_Participacion" ON public."RegistrosAcceso";
                DROP FUNCTION public.registro_acceso_participacion();
                """);

            migrationBuilder.DropCheckConstraint(
                name: "CK_RegistrosAcceso_ConParticipacion",
                table: "RegistrosAcceso");

            migrationBuilder.DropForeignKey(
                name: "FK_RegistrosAcceso_ContratosAcceso_TenantId_ContratoAccesoId_C~",
                table: "RegistrosAcceso");

            migrationBuilder.DropForeignKey(
                name: "FK_RegistrosAcceso_ParticipacionContratoAcceso",
                table: "RegistrosAcceso");

            migrationBuilder.DropIndex(
                name: "IX_RegistrosAcceso_TenantId_ContratoAccesoId_CentroId",
                table: "RegistrosAcceso");

            migrationBuilder.DropIndex(
                name: "IX_RegistrosAcceso_TenantId_ParticipacionContratoAccesoId_Cont~",
                table: "RegistrosAcceso");

            migrationBuilder.DropUniqueConstraint(
                name: "AK_ParticipacionesContratoAcceso_TenantId_Id_ContratoAccesoId_~",
                table: "ParticipacionesContratoAcceso");

            migrationBuilder.DropUniqueConstraint(
                name: "AK_ContratosAcceso_TenantId_Id_CentroId",
                table: "ContratosAcceso");

            migrationBuilder.DropColumn(
                name: "ParticipacionContratoAccesoId",
                table: "RegistrosAcceso");

            migrationBuilder.AddUniqueConstraint(
                name: "AK_ContratosAcceso_TenantId_Id_CentroId_EmpresaContratistaId",
                table: "ContratosAcceso",
                columns: new[] { "TenantId", "Id", "CentroId", "EmpresaContratistaId" });

            migrationBuilder.CreateIndex(
                name: "IX_RegistrosAcceso_TenantId_ContratoAccesoId_CentroId_EmpresaC~",
                table: "RegistrosAcceso",
                columns: new[] { "TenantId", "ContratoAccesoId", "CentroId", "EmpresaContratistaId" });

            migrationBuilder.AddForeignKey(
                name: "FK_RegistrosAcceso_ContratosAcceso_TenantId_ContratoAccesoId_C~",
                table: "RegistrosAcceso",
                columns: new[] { "TenantId", "ContratoAccesoId", "CentroId", "EmpresaContratistaId" },
                principalTable: "ContratosAcceso",
                principalColumns: new[] { "TenantId", "Id", "CentroId", "EmpresaContratistaId" },
                onDelete: ReferentialAction.Restrict);
        }
    }
}
