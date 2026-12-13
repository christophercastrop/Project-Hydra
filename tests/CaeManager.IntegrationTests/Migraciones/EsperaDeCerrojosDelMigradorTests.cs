using System.Diagnostics;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Migraciones;
using CaeManager.IntegrationTests.Arranque;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Migraciones;

public sealed class EsperaDeCerrojosDelMigradorTests
{
    private const string Anterior = "20261212100000_AnadeContactoContratoAcceso";

    [Theory]
    [InlineData("LOCK TABLE public.\"__EFMigrationsHistory\" IN ROW EXCLUSIVE MODE")]
    [InlineData("LOCK TABLE public.\"EventosBandejaSalida\" IN ROW EXCLUSIVE MODE")]
    public async Task Abandona_sin_aplicar_el_lote_y_lo_completa_al_soltar_el_cerrojo(string cerrojo)
    {
        await using var arnes = await ArnesDeArranqueRuntime.CrearAsync(datosDePruebaActivos: false);
        var cadena = arnes.CadenaPropietario;
        await using var db = ContextoMigraciones(cadena);
        await db.GetService<IMigrator>().MigrateAsync(Anterior);
        var anteriores = (await db.Database.GetAppliedMigrationsAsync()).ToArray();
        anteriores.Last().Should().Be(Anterior);
        db.Database.CreateExecutionStrategy().RetriesOnFailure.Should().BeFalse();

        // El trigger de EventosBandejaSalida se crea cuando el lote ya ha alterado RegistrosAcceso.
        await using var otra = new NpgsqlConnection(cadena);
        await otra.OpenAsync();
        await using var transaccion = await otra.BeginTransactionAsync();
        await using (var bloquear = new NpgsqlCommand(cerrojo, otra, transaccion))
            await bloquear.ExecuteNonQueryAsync();

        using var limite = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var reloj = Stopwatch.StartNew();
        var fallo = await Assert.ThrowsAsync<PostgresException>(() => db.Database.MigrateAsync(limite.Token));
        reloj.Stop();
        fallo.SqlState.Should().Be(PostgresErrorCodes.LockNotAvailable);
        reloj.Elapsed.TotalSeconds.Should().BeInRange(1.5, 20);

        // La portería debe poder leer de nuevo incluso antes de soltar el cerrojo ajeno.
        await using (var leer = new NpgsqlCommand(
            """LOCK TABLE public."RegistrosAcceso" IN ACCESS SHARE MODE NOWAIT""", otra, transaccion))
            await leer.ExecuteNonQueryAsync();
        await transaccion.RollbackAsync();

        await using var siguiente = ContextoMigraciones(cadena);
        (await siguiente.Database.GetAppliedMigrationsAsync()).Should().Equal(anteriores);
        (await ColumnasDelLoteAsync(otra)).Should().Be(0);

        await siguiente.Database.MigrateAsync();
        (await siguiente.Database.GetPendingMigrationsAsync()).Should().BeEmpty();
        (await ColumnasDelLoteAsync(otra)).Should().Be(2);
    }

    [Fact]
    public async Task La_sesion_de_siembra_conserva_su_limite_despues_de_migrar()
    {
        await using var arnes = await ArnesDeArranqueRuntime.CrearAsync(datosDePruebaActivos: false);
        await using var ambito = arnes.Servicios.CreateAsyncScope();
        var servicios = ambito.ServiceProvider;
        var configuracion = servicios.GetRequiredService<IConfiguration>();
        var cadena = new NpgsqlConnectionStringBuilder(arnes.CadenaPropietario)
        {
            Options = "-c lock_timeout=9s",
            Pooling = false
        }.ConnectionString;
        configuracion["ConnectionStrings:CaeManagerDb"] = cadena;

        await using (var migraciones = ContextoMigraciones(cadena))
        {
            await migraciones.Database.OpenConnectionAsync();
            await migraciones.Database.MigrateAsync();
            (await LimiteAsync(migraciones)).Should().Be("2s");
        }

        await using var siembra = servicios.GetRequiredService<FabricaContextoDeBootstrap>().Crear();
        await siembra.Database.OpenConnectionAsync();
        (await LimiteAsync(siembra)).Should().Be("9s");
    }

    private static CaeManagerDbContext ContextoMigraciones(string cadena) =>
        new(ConexionMigracionesEf.CrearOpciones(cadena), BaseDatosPostgresDePruebas.ProteccionDePruebas,
            new TenantActualAmbiental());

    private static async Task<string?> LimiteAsync(CaeManagerDbContext db)
    {
        await using var consulta = db.Database.GetDbConnection().CreateCommand();
        consulta.CommandText = "SHOW lock_timeout";
        return (string?)await consulta.ExecuteScalarAsync();
    }

    private static async Task<long> ColumnasDelLoteAsync(NpgsqlConnection conexion)
    {
        await using var consulta = new NpgsqlCommand("""
            SELECT count(*) FROM information_schema.columns
            WHERE table_schema = 'public' AND (table_name, column_name) IN (
                ('RegistrosAcceso', 'HoraCorregida'),
                ('CambiosCumplimientoInbound', 'FechadoAlProcesar'))
            """, conexion);
        return (long)(await consulta.ExecuteScalarAsync())!;
    }
}
