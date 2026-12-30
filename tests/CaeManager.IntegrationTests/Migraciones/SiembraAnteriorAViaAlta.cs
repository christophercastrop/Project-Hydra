using CaeManager.Domain.Centros;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace CaeManager.IntegrationTests.Migraciones;

// Solo para insertar en esquemas anteriores a ViaDeAltaCentro. La migración
// y la lectura posterior al Up siguen usando el modelo completo.
internal static class SiembraAnteriorAViaAlta
{
    internal static CaeManagerDbContext Crear(string cadena, Guid tenantId, Action<string>? registrarOrden = null)
    {
        var tenant = new TenantActualAmbiental { TenantId = tenantId };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(cadena, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .ReplaceService<IModelCustomizer, Modelo>()
            .AddInterceptors(new TenantSelladoInterceptor(tenant));
        if (registrarOrden is not null)
            opciones.LogTo(registrarOrden, new[] { RelationalEventId.CommandExecuted });
        return new CaeManagerDbContext(opciones.Options, new EphemeralDataProtectionProvider(), tenant);
    }

    private sealed class Modelo(ModelCustomizerDependencies dependencias) : ModelCustomizer(dependencias)
    {
        public override void Customize(ModelBuilder modelBuilder, DbContext context)
        {
            base.Customize(modelBuilder, context);
            modelBuilder.Entity<Centro>().Ignore(c => c.ViaAlta);
        }
    }
}
