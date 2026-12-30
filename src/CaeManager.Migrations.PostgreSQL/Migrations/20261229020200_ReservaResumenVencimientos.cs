using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations;

public partial class ReservaResumenVencimientos : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE TABLE public."EntregasResumenVencimientos" (
                "Id" uuid CONSTRAINT "PK_EntregasResumenVencimientos" PRIMARY KEY,
                "TenantId" uuid NOT NULL,
                "DiaNegocio" date NOT NULL,
                "HuellaDestinatario" varchar(64) NOT NULL,
                "Confirmada" boolean NOT NULL,
                "Reintentable" boolean NOT NULL
            );
            CREATE UNIQUE INDEX "UX_EntregasResumen_Tenant_Dia_Destinatario"
            ON public."EntregasResumenVencimientos" ("TenantId", "DiaNegocio", "HuellaDestinatario");
            ALTER TABLE public."EntregasResumenVencimientos" ENABLE ROW LEVEL SECURITY;
            ALTER TABLE ONLY public."EntregasResumenVencimientos" FORCE ROW LEVEL SECURITY;
            CREATE POLICY aislamiento_tenant ON public."EntregasResumenVencimientos"
            USING ("TenantId" = (SELECT public.app_ctx_tenant_id()))
            WITH CHECK ("TenantId" = (SELECT public.app_ctx_tenant_id()));
            REVOKE ALL ON TABLE public."EntregasResumenVencimientos"
            FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
            GRANT SELECT, INSERT, UPDATE ("Confirmada", "Reintentable")
            ON TABLE public."EntregasResumenVencimientos" TO cae_app_runtime;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // El proceso anterior solo recuerda las entregas en memoria. Si el ciclo quedó a
        // medias, perder la reserva puede repetir incluso un correo de resultado incierto.
        migrationBuilder.Sql("""
            LOCK TABLE public."EntregasResumenVencimientos" IN ACCESS EXCLUSIVE MODE;
            DO $reservas$
            BEGIN
                IF pg_catalog.current_setting('transaction_isolation') <> 'read committed' THEN
                    RAISE EXCEPTION 'La reversión requiere READ COMMITTED.' USING ERRCODE = '25000';
                END IF;
                IF pg_catalog.row_security_active('public."EntregasResumenVencimientos"'::regclass) THEN
                    RAISE EXCEPTION 'El migrador debe ver todos los Tenants propietarios.' USING ERRCODE = '42501';
                END IF;
                IF EXISTS (SELECT FROM public."EntregasResumenVencimientos"
                           WHERE "DiaNegocio" >= (CURRENT_TIMESTAMP AT TIME ZONE 'Europe/Madrid')::date
                             AND NOT "Reintentable") THEN
                    RAISE EXCEPTION 'Hay reservas de resumen confirmadas o inciertas. Espere al siguiente día de Madrid.'
                        USING ERRCODE = '23514';
                END IF;
            END $reservas$;
            DROP TABLE public."EntregasResumenVencimientos";
            """);
    }
}
