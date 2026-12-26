using System.Reflection;
using CaeManager.Application.Common;
using CaeManager.Domain.Common;
using CaeManager.Infrastructure.Persistence;
using CaeManager.IntegrationTests.Arranque;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.IntegrationTests.Tenants;

public class FiltroGlobalPorTenantPropietarioTests
{
    [Fact]
    public async Task Cada_entidad_con_Tenant_filtra_por_el_Tenant_activo_y_sin_Tenant_activo_devuelve_cero_filas()
    {
        await using var arnes = await ArnesDeArranqueRuntime.CrearAsync(datosDePruebaActivos: false);
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        await using var modelo = arnes.Servicios.CreateAsyncScope();
        var db = modelo.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var tipos = db.Model.GetEntityTypes().Select(t => t.ClrType)
            .Where(t => typeof(EntidadConTenant).IsAssignableFrom(t)).ToList();
        tipos.Should().NotBeEmpty();

        var metodo = typeof(FiltroGlobalPorTenantPropietarioTests)
            .GetMethod(nameof(ConsultarAsync), BindingFlags.Static | BindingFlags.NonPublic)!;
        var consultas = tipos.ToDictionary(t => t, t => metodo.MakeGenericMethod(t).CreateDelegate<Consulta>());

        using (AmbitoTenantExplicito.Establecer(a))
            await ComprobarAsync([a]);
        using (AmbitoTenantExplicito.Establecer(b))
            await ComprobarAsync([b]);
        await ComprobarAsync([]);

        async Task ComprobarAsync(Guid[] esperados)
        {
            await using var scope = arnes.Servicios.CreateAsyncScope();
            var contexto = scope.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
            await contexto.Database.OpenConnectionAsync();
            foreach (var (tipo, consultar) in consultas)
            {
                var visibles = await consultar(contexto, a, b);
                visibles.Should().Equal(esperados, "el filtro de {0} debe seguir el Tenant activo", tipo.FullName);
            }
        }
    }

    private delegate Task<List<Guid>> Consulta(CaeManagerDbContext db, Guid a, Guid b);

    private static Task<List<Guid>> ConsultarAsync<T>(CaeManagerDbContext db, Guid a, Guid b) where T : EntidadConTenant
    {
        // La fuente proporciona las dos filas a cada DbSet en PostgreSQL. EF compone sobre ellas
        // el filtro real del modelo, independientemente de las políticas de las tablas físicas.
        // Las entidades con baja lógica reciben además una fila eliminada del primer propietario.
        var conBaja = typeof(EntidadBase).IsAssignableFrom(typeof(T));
        return db.Set<T>().FromSql($"""
                SELECT {a} AS "TenantId", FALSE AS "EstaEliminado"
                UNION ALL SELECT {b}, FALSE
                UNION ALL SELECT {a}, TRUE WHERE {conBaja}
                """)
            .Select(e => e.TenantId)
            .ToListAsync();
    }
}
