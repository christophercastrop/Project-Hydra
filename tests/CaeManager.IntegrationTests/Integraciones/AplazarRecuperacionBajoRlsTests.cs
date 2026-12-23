using CaeManager.Application.Common;
using CaeManager.Domain.Integraciones;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using CaeManager.IntegrationTests.Arranque;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CaeManager.IntegrationTests.Integraciones;

/// <summary>
/// <see cref="IEventoWebhookRepository.AplazarRecuperacionAsync"/> escribe sin pasar por <c>SaveChanges</c>: se comprueba con la
/// identidad de tráfico y los interceptores de producción que no alcanza un evento de otro Tenant propietario.
/// </summary>
public class AplazarRecuperacionBajoRlsTests
{
    private static readonly TimeSpan Umbral = TimeSpan.FromMinutes(15);

    [Fact]
    public async Task Aplazar_un_evento_de_otro_Tenant_propietario_no_afecta_a_ninguna_fila()
    {
        var propietario = new Tenant("Tenant propietario del evento");
        var otro = new Tenant("Otro Tenant propietario");
        await using var arnes = await ArnesDeArranqueRuntime.CrearAsync(datosDePruebaActivos: false);
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(arnes.CadenaPropietario).Options;
        await using (var siembra = new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), new TenantActualAmbiental()))
        {
            siembra.Tenants.AddRange(propietario, otro);
            await siembra.SaveChangesAsync();
        }

        var eventoId = await EnElTenantAsync(arnes, propietario.Id, SembrarEstancadoAsync);
        var antes = await EnElTenantAsync(arnes, propietario.Id, bd => LeerAsync(bd, eventoId));
        var ahora = DateTime.UtcNow;

        await EnElTenantAsync(arnes, otro.Id, async bd =>
        {
            (await bd.Database.SqlQuery<string>($"SELECT current_user::text AS \"Value\"").SingleAsync())
                .Should().Be("cae_app_runtime", "control: es la identidad de tráfico");
            await new EventoWebhookRepository(bd).AplazarRecuperacionAsync(eventoId, Umbral, ahora);
            (await bd.EventosWebhook.IgnoreQueryFilters().Where(e => e.Id == eventoId)
                    .ExecuteUpdateAsync(s => s.SetProperty(e => e.IniciadoEnUtc, ahora)))
                .Should().Be(0, "sin el filtro de EF, lo impide RLS");
            return true;
        });

        (await EnElTenantAsync(arnes, propietario.Id, bd => LeerAsync(bd, eventoId))).Should().Be(antes);

        await EnElTenantAsync(arnes, propietario.Id, async bd =>
        {
            await new EventoWebhookRepository(bd).AplazarRecuperacionAsync(eventoId, Umbral, ahora);
            return true;
        });

        var despues = await EnElTenantAsync(arnes, propietario.Id, bd => LeerAsync(bd, eventoId));
        (despues.Estado, despues.Intentos).Should().Be((antes.Estado, antes.Intentos));
        despues.IniciadoEnUtc.Should().BeCloseTo(ahora, TimeSpan.FromMilliseconds(1), "control: bajo su propio Tenant propietario sí se aplaza");
    }

    private static async Task<T> EnElTenantAsync<T>(ArnesDeArranqueRuntime arnes, Guid tenantPropietarioId, Func<CaeManagerDbContext, Task<T>> accion)
    {
        using var coordenada = AmbitoTenantExplicito.Establecer(tenantPropietarioId);
        await using var ambito = arnes.Servicios.CreateAsyncScope();
        return await accion(ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>());
    }

    private static async Task<Guid> SembrarEstancadoAsync(CaeManagerDbContext bd)
    {
        var conexion = new ConexionIntegracion("+34600000001", "Línea de prueba", proveedor: ProveedorIntegracion.WhatsApp);
        var evento = new EventoWebhook(conexion.Id, "{}");
        evento.MarcarEnProceso();
        bd.AddRange(conexion, evento);
        await bd.SaveChangesAsync();
        await bd.EventosWebhook.Where(e => e.Id == evento.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.IniciadoEnUtc, DateTime.UtcNow.AddHours(-1)));
        return evento.Id;
    }

    private static async Task<(EstadoEventoWebhook Estado, int Intentos, DateTime? IniciadoEnUtc)> LeerAsync(CaeManagerDbContext bd, Guid id)
    {
        var evento = await bd.EventosWebhook.AsNoTracking().SingleAsync(e => e.Id == id);
        return (evento.Estado, evento.Intentos, evento.IniciadoEnUtc);
    }
}
