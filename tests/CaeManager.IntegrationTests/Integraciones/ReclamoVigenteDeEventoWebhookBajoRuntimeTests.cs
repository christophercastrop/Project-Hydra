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
/// Dos reclamos del mismo evento, en contextos independientes conectados como <c>cae_app_runtime</c> y con la recuperación, la
/// devolución y el reclamo reales: solo el vigente guarda el final. PostgreSQL guarda <c>IniciadoEnUtc</c> en microsegundos,
/// así que también se comprueba que quien acaba de reclamar puede cerrar.
/// </summary>
public class ReclamoVigenteDeEventoWebhookBajoRuntimeTests
{
    private static readonly TimeSpan Umbral = TimeSpan.FromMinutes(15);

    [Theory]
    [InlineData(ProveedorIntegracion.Microsoft365, false)]
    [InlineData(ProveedorIntegracion.Microsoft365, true)]
    [InlineData(ProveedorIntegracion.WhatsApp, false)]
    [InlineData(ProveedorIntegracion.WhatsApp, true)]
    public async Task Tras_recuperarlo_y_reclamarlo_otro_el_reclamo_antiguo_no_guarda_el_final(ProveedorIntegracion proveedor, bool falla)
    {
        await using var arnes = await ArnesDeArranqueRuntime.CrearAsync(datosDePruebaActivos: false);
        using var coordenada = AmbitoTenantExplicito.Establecer(await SembrarAsync(arnes, proveedor));
        await using var antiguo = arnes.Servicios.CreateAsyncScope();
        await using var nuevo = arnes.Servicios.CreateAsyncScope();
        var (bdAntiguo, bdNuevo) = (Contexto(antiguo), Contexto(nuevo));
        (await bdAntiguo.Database.SqlQuery<string>($"SELECT current_user::text AS \"Value\"").SingleAsync())
            .Should().Be("cae_app_runtime", "control: es la identidad de tráfico");

        var delAntiguo = await new EventoWebhookRepository(bdAntiguo).ReclamarSiguientePendienteAsync(proveedor);
        await bdNuevo.EventosWebhook.ExecuteUpdateAsync(s => s.SetProperty(e => e.IniciadoEnUtc, DateTime.UtcNow.AddMinutes(-20)));
        (await new EventoWebhookRepository(bdNuevo).RecuperarEstancadoAsync(delAntiguo!.Id, Umbral))
            .Should().NotBeNull("control: lo recupera");
        await bdNuevo.EventosWebhook.ExecuteUpdateAsync(s => s.SetProperty(e => e.SiguienteIntentoEnUtc, (DateTime?)null));
        bdNuevo.ChangeTracker.Clear();
        var delNuevo = await new EventoWebhookRepository(bdNuevo).ReclamarSiguientePendienteAsync(proveedor);
        delNuevo!.Id.Should().Be(delAntiguo.Id, "control: es el mismo evento");

        if (falla)
            delAntiguo.RegistrarFallo("tarde");
        else
            delAntiguo.MarcarProcesado();
        await bdAntiguo.Invoking(c => c.SaveChangesAsync()).Should().ThrowAsync<DbUpdateConcurrencyException>();
        (await LeerAsync(arnes)).Should().Be((EstadoEventoWebhook.Procesando, 1));

        delNuevo.MarcarProcesado();
        await bdNuevo.SaveChangesAsync();
        (await LeerAsync(arnes)).Should().Be((EstadoEventoWebhook.Completado, 1));
    }

    /// <summary>Estado e Intentos vuelven a coincidir: solo los distingue <c>IniciadoEnUtc</c>.</summary>
    [Fact]
    public async Task Tras_devolverlo_y_reclamarlo_otro_con_los_mismos_intentos_el_reclamo_antiguo_no_guarda_el_final()
    {
        const ProveedorIntegracion proveedor = ProveedorIntegracion.Microsoft365;
        await using var arnes = await ArnesDeArranqueRuntime.CrearAsync(datosDePruebaActivos: false);
        using var coordenada = AmbitoTenantExplicito.Establecer(await SembrarAsync(arnes, proveedor));
        await using var antiguo = arnes.Servicios.CreateAsyncScope();
        await using var apagado = arnes.Servicios.CreateAsyncScope();
        await using var nuevo = arnes.Servicios.CreateAsyncScope();

        var delAntiguo = await new EventoWebhookRepository(Contexto(antiguo)).ReclamarSiguientePendienteAsync(proveedor);
        (await new EventoWebhookRepository(Contexto(apagado)).DevolverAPendienteAsync(delAntiguo!.Id, delAntiguo.Intentos))
            .Should().NotBeNull("control: se devuelve");
        var delNuevo = await new EventoWebhookRepository(Contexto(nuevo)).ReclamarSiguientePendienteAsync(proveedor);
        (delNuevo!.Estado, delNuevo.Intentos).Should().Be((delAntiguo.Estado, delAntiguo.Intentos), "control");

        delAntiguo.MarcarProcesado();
        await Contexto(antiguo).Invoking(c => c.SaveChangesAsync()).Should().ThrowAsync<DbUpdateConcurrencyException>();

        delNuevo.MarcarProcesado();
        await Contexto(nuevo).SaveChangesAsync();
        (await LeerAsync(arnes)).Should().Be((EstadoEventoWebhook.Completado, 0));
    }

    private static CaeManagerDbContext Contexto(AsyncServiceScope ambito) => ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();

    private static async Task<Guid> SembrarAsync(ArnesDeArranqueRuntime arnes, ProveedorIntegracion proveedor)
    {
        var propietario = new Tenant("Tenant propietario del evento");
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(arnes.CadenaPropietario).Options;
        await using (var siembra = new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), new TenantActualAmbiental()))
        {
            siembra.Tenants.Add(propietario);
            await siembra.SaveChangesAsync();
        }

        using var coordenada = AmbitoTenantExplicito.Establecer(propietario.Id);
        await using var ambito = arnes.Servicios.CreateAsyncScope();
        var bd = Contexto(ambito);
        var conexion = new ConexionIntegracion("conexion-de-prueba", "Conexión de prueba", proveedor: proveedor);
        bd.AddRange(conexion, new EventoWebhook(conexion.Id, "{}"));
        await bd.SaveChangesAsync();
        return propietario.Id;
    }

    private static async Task<(EstadoEventoWebhook Estado, int Intentos)> LeerAsync(ArnesDeArranqueRuntime arnes)
    {
        await using var ambito = arnes.Servicios.CreateAsyncScope();
        var evento = await Contexto(ambito).EventosWebhook.AsNoTracking().SingleAsync();
        return (evento.Estado, evento.Intentos);
    }
}