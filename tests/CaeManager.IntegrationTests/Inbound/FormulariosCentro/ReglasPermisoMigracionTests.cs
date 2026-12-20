using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.FormulariosCentro;

public class ReglasPermisoMigracionTests : IAsyncLifetime
{
    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionDeBaseVacia();
    public Task InitializeAsync() => Task.CompletedTask;
    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    [Fact]
    public async Task Revertir_sin_historial_y_volver_a_aplicar_restablece_el_aislamiento_y_los_privilegios()
    {
        const string anterior = "20261217123157_IndiceRevalidacionPorTenantOrigen";
        const string actual = "20261217134926_ReglasDocumentalesPermisoCentro";
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(
            _cadena, n => n.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"));
        await using var contexto = new CaeManagerDbContext(opciones.Options, new EphemeralDataProtectionProvider(),
            new TenantActualAmbiental { TenantId = Guid.NewGuid() });
        var migrador = contexto.GetService<IMigrator>();
        await migrador.MigrateAsync(actual);
        await migrador.MigrateAsync(anterior);
        (await contexto.Database.GetAppliedMigrationsAsync()).Last().Should().Be(anterior);

        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var orden = conexion.CreateCommand();
        orden.CommandText = """
            SELECT to_regclass('public."ReglasDocumentalesPermisoCentro"') IS NULL
                AND to_regprocedure('public.app_proteger_regla_documental_permiso()') IS NULL
            """;
        (await orden.ExecuteScalarAsync()).Should().Be(true);

        await migrador.MigrateAsync(actual);
        (await contexto.Database.GetAppliedMigrationsAsync()).Last().Should().Be(actual);
        orden.CommandText = """
            SELECT c.relrowsecurity AND c.relforcerowsecurity
                AND EXISTS (SELECT 1 FROM pg_trigger t WHERE t.tgrelid = c.oid
                    AND t.tgname = 'TR_ReglaDocumentalPermisoCentro_Vigencia' AND t.tgenabled = 'O')
                AND (SELECT array_agg(p.polname::text) FROM pg_policy p WHERE p.polrelid = c.oid) = ARRAY['aislamiento_tenant']
                AND has_table_privilege('cae_app_runtime', c.oid, 'SELECT')
                AND has_table_privilege('cae_app_runtime', c.oid, 'INSERT')
                AND NOT has_table_privilege('cae_app_runtime', c.oid, 'UPDATE, DELETE, TRUNCATE, REFERENCES, TRIGGER')
                AND NOT has_any_column_privilege('cae_app_runtime', c.oid, 'UPDATE')
                AND NOT EXISTS (
                    SELECT 1 FROM unnest(ARRAY['cae_app_soporte','cae_app_aprovisionamiento']) rol
                    WHERE has_table_privilege(rol, c.oid, 'SELECT, INSERT, UPDATE, DELETE, TRUNCATE, REFERENCES, TRIGGER')
                       OR has_any_column_privilege(rol, c.oid, 'SELECT, INSERT, UPDATE, REFERENCES'))
            FROM pg_class c WHERE c.oid = 'public."ReglasDocumentalesPermisoCentro"'::regclass
            """;
        (await orden.ExecuteScalarAsync()).Should().Be(true);
    }
}
