using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.FormulariosCentro;

public class PublicacionFormularioCentroMigracionTests : IAsyncLifetime
{
    private readonly PublicacionFormularioCentroBajoRuntimeTests _datos = new(BaseDatosPostgresDePruebas.CadenaConexionDeBaseVacia());

    public Task InitializeAsync() => _datos.InitializeAsync();
    public Task DisposeAsync() => _datos.DisposeAsync();

    [Fact]
    public async Task Revertir_solo_es_posible_sin_publicaciones_y_la_tabla_se_puede_recrear()
    {
        await using var contexto = _datos.ContextoDePublicacion();
        var migrador = contexto.GetService<IMigrator>();
        var anterior = (await contexto.Database.GetAppliedMigrationsAsync()).TakeWhile(m =>
            !m.EndsWith("_PublicacionFormularioCentro", StringComparison.Ordinal)).Last();
        await migrador.MigrateAsync(anterior);
        await migrador.MigrateAsync();
        _datos.PrepararPublicacion(contexto);
        await contexto.SaveChangesAsync();
        var error = await Assert.ThrowsAsync<PostgresException>(() => migrador.MigrateAsync(anterior));
        error.SqlState.Should().Be(PostgresErrorCodes.RaiseException);
        (await contexto.PublicacionesFormularioCentro.CountAsync()).Should().Be(1);
    }
}
