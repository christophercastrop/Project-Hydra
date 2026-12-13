using CaeManager.Application.Common;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace CaeManager.Infrastructure.Persistence;

public partial class CaeManagerDbContext
{
    // Las mismas opciones de bootstrap (identidad, interceptores y reintentos), con un rastreador por Tenant TEC.
    // EF almacena el modelo por tipo de contexto. Estos testigos solo se aplican a la confirmación de la demo.
    internal CaeManagerDbContext CrearContextoConfirmacionDemo() =>
        new ContextoConfirmacionDemo((DbContextOptions<CaeManagerDbContext>)this.GetService<IDbContextOptions>(),
            dataProtectionProvider, tenantActual);

    private sealed class ContextoConfirmacionDemo(
        DbContextOptions<CaeManagerDbContext> opciones, IDataProtectionProvider proteccion, ITenantActual tenant)
        : CaeManagerDbContext(opciones, proteccion, tenant)
    {
        protected override void OnModelCreating(ModelBuilder builder)
        {
            base.OnModelCreating(builder);
            var asignacion = builder.Entity<AsignacionTrabajadorContratoAcceso>();
            asignacion.Property(a => a.TenantId).IsConcurrencyToken();
            asignacion.Property(a => a.TenantTceId).IsConcurrencyToken();
            asignacion.Property(a => a.AsignadaEnUtc).IsConcurrencyToken();
            asignacion.Property(a => a.Estado).IsConcurrencyToken();
            asignacion.Property(a => a.RetiradaEnUtc).IsConcurrencyToken();
        }
    }
}
