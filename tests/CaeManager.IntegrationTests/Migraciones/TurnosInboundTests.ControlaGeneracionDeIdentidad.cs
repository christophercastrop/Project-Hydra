using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Migraciones;

public sealed partial class TurnosInboundTests
{
    [Fact]
    public async Task ControlaGeneracionDeIdentidad_conserva_el_contrato_anterior_al_revertir()
    {
        await using var db = Contexto();
        await MigrarAsync(db, "FijaRevisionDocumental");
        var anterior = await CatalogoAsync(db);
        await MigrarAsync(db, "ControlaGeneracionDeIdentidad");
        (await db.Database.SqlQuery<bool>($"""
            SELECT has_column_privilege('cae_app_runtime','public."ConfiguracionesInboundTenant"','RevalidacionIdentidad','UPDATE')
              AND has_column_privilege('cae_app_runtime','public."VeredictosInbound"','GeneracionIdentidadVista','SELECT')
              AND NOT has_column_privilege('cae_app_runtime','public."VeredictosInbound"','GeneracionIdentidadVista','UPDATE')
              AND NOT has_column_privilege('cae_app_soporte','public."VeredictosInbound"','GeneracionIdentidadVista','SELECT')
              AND NOT has_function_privilege('cae_app_runtime','public.fija_generacion_veredicto()','EXECUTE')
              AND has_function_privilege('cae_app_runtime','public.app_inbound_bloquear_trabajador_del_documento(uuid,uuid,uuid,uuid)','EXECUTE')
              AND NOT has_function_privilege('cae_app_soporte','public.app_inbound_bloquear_trabajador_del_documento(uuid,uuid,uuid,uuid)','EXECUTE')
              AND NOT has_function_privilege('cae_app_aprovisionamiento','public.app_inbound_bloquear_trabajador_del_documento(uuid,uuid,uuid,uuid)','EXECUTE')
              AND NOT has_table_privilege('cae_app_runtime','public."ColaRevisionIdentidad"','SELECT')
              AND has_column_privilege('cae_app_runtime','public."ColaRevisionIdentidad"','EvidenciaId','SELECT')
              AND NOT has_column_privilege('cae_app_runtime','public."ColaRevisionIdentidad"','TrabajadorOrigenId','SELECT')
              AND NOT has_column_privilege('cae_app_runtime','public."ColaRevisionIdentidad"','TestigoDiferido','SELECT')
              AND has_function_privilege('cae_app_runtime','public.testigo_revision_diferida(uuid)','EXECUTE')
              AND NOT has_function_privilege('cae_app_soporte','public.testigo_revision_diferida(uuid)','EXECUTE')
              AND NOT has_function_privilege('cae_app_aprovisionamiento','public.testigo_revision_diferida(uuid)','EXECUTE')
              AND NOT has_column_privilege('cae_app_soporte','public."ColaRevisionIdentidad"','EvidenciaId','SELECT')
              AND (SELECT relforcerowsecurity FROM pg_class WHERE oid='public."GeneracionesCarne"'::regclass) AS "Value"
            """).SingleAsync()).Should().BeTrue();
        await MigrarAsync(db, "FijaRevisionDocumental");
        (await CatalogoAsync(db)).Should().Be(anterior);
        (await db.Database.SqlQuery<bool>($"""
            SELECT to_regclass('public."GeneracionesIdentidad"') IS NULL
              AND to_regprocedure('public.fija_generacion_veredicto()') IS NULL
              AND to_regprocedure('public.app_inbound_bloquear_trabajador_del_documento(uuid,uuid,uuid,uuid)') IS NULL
              AND NOT EXISTS (SELECT FROM pg_attribute WHERE attrelid='public."VeredictosInbound"'::regclass
                              AND attname='GeneracionIdentidadVista' AND NOT attisdropped)
              AND to_regprocedure('public.testigo_revision_diferida(uuid)') IS NULL
              AND to_regprocedure('public.renueva_revision_al_confirmar()') IS NULL AS "Value"
            """).SingleAsync()).Should().BeTrue();
    }
}
