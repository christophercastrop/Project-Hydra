using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace CaeManager.Infrastructure.Persistence.Migraciones;

public static class ConexionMigracionesEf
{
    public static DbContextOptions<CaeManagerDbContext> CrearOpciones(string cadena)
    {
        var conexion = PrepararCadena(cadena, Environment.GetEnvironmentVariable("PGOPTIONS"));
        return new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(conexion, npgsql => npgsql
                .MigrationsAssembly("CaeManager.Migrations.PostgreSQL")
                .ExecutionStrategy(dependencias => new NonRetryingExecutionStrategy(dependencias)))
            .Options;
    }

    internal static string PrepararCadena(string cadena, string? opcionesEntorno)
    {
        var conexion = new NpgsqlConnectionStringBuilder(cadena);
        if (conexion.Multiplexing)
            throw new InvalidOperationException(
                "Desactiva Multiplexing en CaeManagerDb para migrar sin pool de conexiones.");

        // Mientras espera otro cerrojo, la migración en curso conserva los de su transacción.
        // El límite se aplica a cada espera. Las migraciones ya confirmadas se conservan.
        const string limite = "-c lock_timeout=2s";
        conexion.Pooling = false;
        var previas = conexion.Options ?? opcionesEntorno;
        conexion.Options = string.IsNullOrEmpty(previas) ? limite : $"{previas} {limite}";
        return conexion.ConnectionString;
    }
}
