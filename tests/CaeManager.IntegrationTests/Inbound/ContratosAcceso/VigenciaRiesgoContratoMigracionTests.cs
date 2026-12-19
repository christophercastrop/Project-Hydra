using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.ContratosAcceso;

public class VigenciaRiesgoContratoMigracionTests : IAsyncLifetime
{
    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionDeBaseVacia();
    public Task InitializeAsync() => Task.CompletedTask;
    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    [Fact]
    public async Task Revertir_y_reaplicar_conserva_el_catalogo_y_no_concede_escritura_al_Tenant()
    {
        const string anterior = "20261217151620_ConservaMotivosSombraInbound";
        const string actual = "20261217173835_VigenciaRiesgoContrato";
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(
            _cadena, n => n.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"));
        await using var contexto = new CaeManagerDbContext(opciones.Options, new EphemeralDataProtectionProvider(),
            new TenantActualAmbiental { TenantId = Guid.NewGuid() });
        var migrador = contexto.GetService<IMigrator>();
        await migrador.MigrateAsync(actual);
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var orden = conexion.CreateCommand();
        orden.CommandText = """
            INSERT INTO public."CatalogoRiesgos" ("Id","Codigo","Nombre","EsOtro","Activo")
            VALUES (gen_random_uuid(),'riesgo-ensayo','Ensayo',false,true)
            """;
        await orden.ExecuteNonQueryAsync();
        await migrador.MigrateAsync(anterior);
        orden.CommandText = """
            SELECT to_regprocedure('public.app_proteger_vigencia_riesgo_contrato()') IS NULL
                AND EXISTS (SELECT 1 FROM public."CatalogoRiesgos" WHERE "Codigo" = 'riesgo-ensayo')
            """;
        (await orden.ExecuteScalarAsync()).Should().Be(true);
        await migrador.MigrateAsync(actual);
        orden.CommandText = """
            SELECT NOT f.prosecdef AND NOT has_function_privilege('cae_app_runtime', f.oid, 'EXECUTE')
                AND NOT has_any_column_privilege('cae_app_runtime', 'public."CatalogoRiesgos"', 'UPDATE')
                AND (SELECT count(*) FROM pg_trigger t WHERE t.tgfoid = f.oid AND t.tgenabled = 'O') = 2
                AND EXISTS (SELECT 1 FROM public."CatalogoRiesgos" WHERE "Codigo" = 'riesgo-ensayo')
            FROM pg_proc f WHERE f.oid = 'public.app_proteger_vigencia_riesgo_contrato()'::regprocedure
            """;
        (await orden.ExecuteScalarAsync()).Should().Be(true);
    }
}
