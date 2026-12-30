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
    private const string Vigencias = "20261212130000_AnadeVigenciasCumplimientoInbound";

    [Theory]
    [InlineData("LOCK TABLE public.\"__EFMigrationsHistory\" IN ROW EXCLUSIVE MODE", true)]
    [InlineData("LOCK TABLE public.\"EventosBandejaSalida\" IN ROW EXCLUSIVE MODE", false)]
    public async Task Conserva_solo_el_prefijo_confirmado_y_completa_las_pendientes_al_soltar_el_cerrojo(
        string cerrojo, bool bloqueaHistorial)
    {
        await using var arnes = await ArnesDeArranqueRuntime.CrearAsync(datosDePruebaActivos: false, baseSinMigrar: true);
        var cadena = arnes.CadenaPropietario;
        await using var db = ContextoMigraciones(cadena);
        await db.GetService<IMigrator>().MigrateAsync(Anterior);
        var todas = db.Database.GetMigrations().ToList();
        var anteriores = (await db.Database.GetAppliedMigrationsAsync()).ToArray();
        anteriores.Last().Should().Be(Anterior);
        anteriores.Should().Equal(todas.Take(anteriores.Length));
        var indiceVigencias = todas.IndexOf(Vigencias);
        indiceVigencias.Should().BeGreaterThan(anteriores.Length);
        db.Database.CreateExecutionStrategy().RetriesOnFailure.Should().BeFalse();

        // Mantenemos la sesión abierta para que el cierre no oculte cerrojos retenidos.
        await db.Database.OpenConnectionAsync();
        var sesion = (NpgsqlConnection)db.Database.GetDbConnection();
        var pid = sesion.ProcessID;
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

        sesion.ProcessID.Should().Be(pid);
        await using (var cerrojos = new NpgsqlCommand(
            "SELECT count(*) FROM pg_locks WHERE pid = @pid", otra, transaccion))
        {
            cerrojos.Parameters.AddWithValue("pid", pid);
            ((long)(await cerrojos.ExecuteScalarAsync())!).Should().Be(0);
        }

        // La portería debe poder leer de nuevo incluso antes de soltar el cerrojo ajeno.
        await using (var leer = new NpgsqlCommand(
            """LOCK TABLE public."RegistrosAcceso" IN ACCESS SHARE MODE NOWAIT""", otra, transaccion))
            await leer.ExecuteNonQueryAsync();
        await transaccion.RollbackAsync();

        // El historial se bloquea antes de la primera pendiente. El trigger de EventosBandejaSalida
        // se crea dentro de Vigencias, después de crear la tabla y añadir FechadoAlProcesar.
        await using var siguiente = ContextoMigraciones(cadena);
        var prefijo = todas.Take(bloqueaHistorial ? anteriores.Length : indiceVigencias);
        (await siguiente.Database.GetAppliedMigrationsAsync()).Should().Equal(prefijo);
        var efectos = await EfectosAsync(otra);
        efectos.HoraCorregida.Should().Be(!bloqueaHistorial);
        efectos.FechadoAlProcesar.Should().BeFalse();
        efectos.TablaVigencias.Should().BeFalse();

        await siguiente.Database.MigrateAsync();
        (await siguiente.Database.GetAppliedMigrationsAsync()).Should().Equal(todas);
        (await siguiente.Database.GetPendingMigrationsAsync()).Should().BeEmpty();
        (await EfectosAsync(otra)).Should().Be((true, true, true));
    }

    [Fact]
    public async Task La_sesion_de_siembra_conserva_su_limite_despues_de_migrar()
    {
        await using var arnes = await ArnesDeArranqueRuntime.CrearAsync(datosDePruebaActivos: false, baseSinMigrar: true);
        await using var ambito = arnes.Servicios.CreateAsyncScope();
        var servicios = ambito.ServiceProvider;
        var configuracion = servicios.GetRequiredService<IConfiguration>();
        var conexion = new NpgsqlConnectionStringBuilder(arnes.CadenaPropietario) { Pooling = false };
        conexion.Options += " -c lock_timeout=9s";
        var cadena = conexion.ConnectionString;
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

    private static async Task<(bool HoraCorregida, bool FechadoAlProcesar, bool TablaVigencias)> EfectosAsync(
        NpgsqlConnection conexion)
    {
        await using var consulta = new NpgsqlCommand("""
            SELECT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = 'public'
                           AND table_name = 'RegistrosAcceso' AND column_name = 'HoraCorregida'),
                   EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = 'public'
                           AND table_name = 'CambiosCumplimientoInbound' AND column_name = 'FechadoAlProcesar'),
                   to_regclass('public."VigenciasCumplimientoInbound"') IS NOT NULL
            """, conexion);
        await using var fila = await consulta.ExecuteReaderAsync();
        await fila.ReadAsync();
        return (fila.GetBoolean(0), fila.GetBoolean(1), fila.GetBoolean(2));
    }
}
