using System.Reflection;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Migraciones;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Migraciones;

public class PrepararBaseNuevaLocalTests
{
    [Theory]
    [InlineData("fuera.example.invalid", "pruebas", false)]
    [InlineData("localhost", "con-guion", false)]
    [InlineData("127.0.0.1", "conñ", false)]
    [InlineData("localhost", "0123456789012345678901234567890123456789012345678901234567890123", false)]
    [InlineData("localhost", "pruebas_1", true)]
    public async Task Solo_se_consulta_la_existencia_de_bases_locales_con_nombre_admitido(
        string host, string nombre, bool consultar)
    {
        var creador = DispatchProxy.Create<IRelationalDatabaseCreator, BaseExistente>();
        await using var proveedor = new ServiceCollection().AddEntityFrameworkNpgsql()
            .AddScoped<IRelationalDatabaseCreator>(_ => creador).BuildServiceProvider();
        var cadena = new NpgsqlConnectionStringBuilder { Host = host, Database = nombre }.ConnectionString;
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(cadena).UseInternalServiceProvider(proveedor).Options;
        await using var contexto = new CaeManagerDbContext(opciones,
            BaseDatosPostgresDePruebas.ProteccionDePruebas, new TenantActualAmbiental());

        await ConexionMigracionesEf.PrepararBaseNuevaLocalAsync(contexto);

        Assert.Equal(consultar, ((BaseExistente)creador).Consultada);
        Assert.Equal(cadena, contexto.Database.GetConnectionString());
    }

    // Impide que incluso una regresión abra conexiones o ejecute operaciones de creación.
    public class BaseExistente : DispatchProxy
    {
        public bool Consultada { get; private set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name != nameof(IRelationalDatabaseCreator.ExistsAsync))
                throw new NotSupportedException();
            Consultada = true;
            return Task.FromResult(true);
        }
    }
}
