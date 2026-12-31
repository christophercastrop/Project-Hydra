using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using Npgsql.EntityFrameworkCore.PostgreSQL.Migrations.Operations;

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

    /// <summary>
    /// Una base recién creada por este proceso no tiene lectores anteriores al corte 3.
    /// Una base existente, incluso sin historial, sigue necesitando la acreditación habitual.
    /// </summary>
    public static async Task PrepararBaseNuevaLocalAsync(CaeManagerDbContext contexto)
    {
        if (contexto.Database.GetConnectionString() is not { } cadena)
            return;

        var conexion = new NpgsqlConnectionStringBuilder(cadena);
        if (conexion.Host is not ("localhost" or "127.0.0.1" or "::1")
            || conexion.Database is not { Length: > 0 and <= 63 } nombre
            || nombre.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_'))
            return;

        var creador = contexto.Database.GetService<IRelationalDatabaseCreator>();
        if (await creador.ExistsAsync())
            return;

        // CreateAsync de Npgsql admite que otra sesión gane la carrera por el nombre.
        // Ejecutar la operación de creación directamente para que ese conflicto aborte
        // sin declarar la retirada de lectores sobre una base ajena.
        var crear = new NpgsqlCreateDatabaseOperation { Name = nombre, Template = "template0" };
        var ordenes = contexto.GetService<IMigrationsSqlGenerator>().Generate([crear]);
        var mantenimiento = new NpgsqlConnectionStringBuilder(conexion.ConnectionString) { Database = "postgres" };
        contexto.Database.SetConnectionString(mantenimiento.ConnectionString);
        try
        {
            await contexto.GetService<IMigrationCommandExecutor>()
                .ExecuteNonQueryAsync(ordenes, contexto.GetService<IRelationalConnection>());
            conexion.Options = $"{conexion.Options} -c talveg.inbound_04=sin_anteriores_al_corte_3:{nombre}".TrimStart();
        }
        finally
        {
            contexto.Database.SetConnectionString(conexion.ConnectionString);
        }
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
