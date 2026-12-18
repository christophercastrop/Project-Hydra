using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace CaeManager.Migrations.PostgreSQL.Migrations;

[DbContext(typeof(CaeManagerDbContext))]
[Migration("20261218060000_CierreReservaSombraInbound")]
public sealed class CierreReservaSombraInbound : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(PropietarioFuncionesInbound.Comprobar);
        // Misma reserva que en ObservacionesSombraInbound. Solo se devuelve una fecha del Tenant TCE.
        // El llamador no elige el Tenant TEC, el contrato ni los documentos de la cadena.
        migrationBuilder.Sql("""
            CREATE FUNCTION public.app_inbound_cierre_reserva_sombra(p_observacion uuid)
            RETURNS timestamptz
            LANGUAGE plpgsql STABLE SECURITY DEFINER
            SET search_path TO 'pg_catalog', 'pg_temp'
            AS $$
            DECLARE
                propuesta record;
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles
                                WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                    RAISE EXCEPTION 'El rol % no evita la RLS: no se puede comprobar la cadena del Tenant propietario', current_user;
                END IF;
                IF NOT COALESCE(public.app_ctx_valido(), false) OR public.app_ctx_usuario_id() IS NOT NULL THEN
                    RETURN NULL;
                END IF;
                SELECT o."TenantId", o."ContratoAccesoId", o."TenantOrigenId", o."DocumentoOrigenId", o."PropuestaEnUtc"
                  INTO propuesta
                  FROM public."ObservacionesSombraInbound" o
                 WHERE o."TenantId" = public.app_ctx_tenant_id() AND o."Id" = p_observacion AND o."OcultaAlGestorCae";
                IF NOT FOUND THEN
                    RETURN NULL;
                END IF;

                -- El original conserva su cierre directo incluso si el TEC ya no conserva el documento.
                -- UNION corta ciclos. Cada salto exige el mismo Tenant propietario, tipo y sujeto.
                RETURN (
                    WITH RECURSIVE cadena(id, desde) AS (
                        SELECT propuesta."DocumentoOrigenId", propuesta."PropuestaEnUtc"
                        UNION
                        SELECT nuevo."Id", GREATEST(c.desde, anterior."SustituidoEnUtc")
                          FROM cadena c
                          JOIN public."Documentos" anterior
                            ON anterior."TenantId" = propuesta."TenantOrigenId" AND anterior."Id" = c.id
                          JOIN public."Documentos" nuevo
                            ON nuevo."TenantId" = anterior."TenantId" AND nuevo."Id" = anterior."SustituidoPorDocumentoId"
                           AND nuevo."TipoDocumentoId" = anterior."TipoDocumentoId"
                           AND nuevo."TrabajadorId" IS NOT DISTINCT FROM anterior."TrabajadorId"
                           AND nuevo."EmpresaId" IS NOT DISTINCT FROM anterior."EmpresaId"
                           AND nuevo."ClienteId" IS NOT DISTINCT FROM anterior."ClienteId"
                           AND nuevo."VehiculoId" IS NOT DISTINCT FROM anterior."VehiculoId"
                           AND nuevo."ProyectoId" IS NOT DISTINCT FROM anterior."ProyectoId"
                    )
                    SELECT min(COALESCE(v."MaterializadoEnUtc", v."DescartadoEnUtc"))
                      FROM cadena c
                      JOIN public."VeredictosInbound" v ON v."DocumentoOrigenId" = c.id
                     WHERE v."TenantId" = propuesta."TenantId" AND v."TenantOrigenId" = propuesta."TenantOrigenId"
                       AND v."ContratoAccesoId" = propuesta."ContratoAccesoId"
                       AND v."RegistradoEnUtc" > propuesta."PropuestaEnUtc" AND v."RegistradoEnUtc" >= c.desde
                       AND v."Via" IN ('Manual', 'Lote') AND v."Estado" IN ('Materializado', 'Descartado')
                );
            END;
            $$;
            REVOKE ALL ON FUNCTION public.app_inbound_cierre_reserva_sombra(uuid)
                FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;
            GRANT EXECUTE ON FUNCTION public.app_inbound_cierre_reserva_sombra(uuid) TO cae_app_runtime;
            """.ReplaceLineEndings("\n"));
    }

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("DROP FUNCTION public.app_inbound_cierre_reserva_sombra(uuid);");
}
