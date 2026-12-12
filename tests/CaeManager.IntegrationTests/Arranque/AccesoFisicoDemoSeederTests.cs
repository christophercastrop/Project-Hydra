using CaeManager.Application.Common;
using CaeManager.Domain.Comercial;
using CaeManager.Domain.Common;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Seed;
using FluentAssertions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CaeManager.IntegrationTests.Arranque;

public class AccesoFisicoDemoSeederTests : IAsyncLifetime
{
    // Cada caso modifica el lote, así que necesita su propia base.
    private readonly InboundDemoSeederFixture _lote = new();

    public Task InitializeAsync() => _lote.InitializeAsync();
    public Task DisposeAsync() => _lote.DisposeAsync();

    public enum Cambio { CierreHoy, RetiradaHoy, BajaLineaInbound }

    [Theory]
    [InlineData(Cambio.CierreHoy, "*contrato de acceso no está activo y vigente*")]
    [InlineData(Cambio.RetiradaHoy, "*participación vigente vinculada*")]
    [InlineData(Cambio.BajaLineaInbound, "*línea Inbound vigente*")]
    public async Task Sin_lectura_en_el_Tenant_TCE_no_crea_porteria_evidencias_ni_credencial(Cambio cambio, string mensaje)
    {
        using var ambito = _lote.Arnes.Servicios.CreateScope();
        var servicios = ambito.ServiceProvider;
        var db = servicios.GetRequiredService<CaeManagerDbContext>();
        var tceId = await db.Tenants.Where(t => t.Nombre == InboundDemoSeeder.NombreTenantTce).Select(t => t.Id).SingleAsync();
        var tecId = await db.Tenants.Where(t => t.Nombre == InboundDemoSeeder.NombreTenantMoncayo).Select(t => t.Id).SingleAsync();
        var hoy = DiaDeNegocio.Hoy();
        Guid contratoId, centroId;
        using (AmbitoTenantExplicito.Establecer(tceId))
        {
            var contrato = await db.ContratosAcceso.Include(c => c.Participaciones)
                .SingleAsync(c => c.Notas == InboundDemoSeeder.Contratos.MoncayoActivo && c.TenantContratistaId == tecId);
            (contratoId, centroId) = (contrato.Id, contrato.CentroId);
            if (cambio == Cambio.BajaLineaInbound)
            {
                // La baja del Producto Contratado corresponde a la plataforma.
                await using var bootstrap = servicios.GetRequiredService<FabricaContextoDeBootstrap>().Crear();
                var linea = await bootstrap.ProductosContratados.SingleAsync(p => p.TenantId == tceId
                    && p.Linea == LineaProductoContratado.Inbound && p.Estado == EstadoProductoContratado.Vigente);
                var ahora = DateTime.UtcNow;
                linea.Finalizar(ahora, ahora);
                await bootstrap.SaveChangesAsync();
            }
            else
            {
                if (cambio == Cambio.CierreHoy)
                {
                    contrato.Finalizar(hoy);
                    contrato.VigenteEn(hoy).Should().BeTrue("el día del cierre aún cuenta para la vigencia histórica");
                }
                else
                {
                    // El relevo sin vínculo mantiene la continuidad del contrato, pero no la lectura de Moncayo.
                    var relevo = await db.ContratosAcceso.Where(c => c.Notas == InboundDemoSeeder.Contratos.RiberaPendiente)
                        .Select(c => c.EmpresaContratistaId).SingleAsync();
                    contrato.AnadirParticipacion(relevo, hoy);
                    await db.SaveChangesAsync();
                    var gestora = await db.Users.Where(u => u.Email == InboundDemoSeeder.EmailGestoraTce).Select(u => u.Id).SingleAsync();
                    contrato.RetirarParticipacion(contrato.EmpresaContratistaId, hoy, gestora, DateTime.UtcNow);
                }
                await db.SaveChangesAsync();
            }
            db.ChangeTracker.Clear();
        }

        using (AmbitoTenantExplicito.Establecer(tecId))
        {
            var dni = DatosPruebaSeeder.GenerarDniValido(63_100_000);
            var trabajador = await db.Trabajadores.Where(t => t.Dni == dni).Select(t => t.Id).SingleAsync();
            var conLectura = await CredencialesDemoInboundAdministrativa.TrabajadoresConLecturaAsync(
                db, tceId, contratoId, centroId, CancellationToken.None);
            conLectura.Should().Contain(trabajador, "el Trabajador aún cumple todas las guardas previas del Tenant TEC");
        }

        var error = await Record.ExceptionAsync(() => SembrarAsync(servicios));
        using (AmbitoTenantExplicito.Establecer(tceId))
        {
            (await db.CredencialesAcceso.AnyAsync()).Should().BeFalse();
            (await db.EvidenciasInbound.AnyAsync()).Should().BeFalse();
            (await db.Users.AnyAsync(u => u.Email == AccesoFisicoDemoSeeder.EmailPorteriaTce)).Should().BeFalse();
        }
        error.Should().BeOfType<InvalidOperationException>().Which.Message.Should().Match(mensaje);
    }

    private Task SembrarAsync(IServiceProvider servicios)
    {
        var configuracion = new ConfigurationBuilder().AddConfiguration(_lote.Configuracion)
            .AddInMemoryCollection(new Dictionary<string, string?> { [AccesoFisicoDemoSeeder.ClaveConfiguracion] = "true" })
            .Build();
        return AccesoFisicoDemoSeeder.SeedAsync(servicios.GetRequiredService<CaeManagerDbContext>(),
            servicios.GetRequiredService<UserManager<ApplicationUser>>(), configuracion, EntornoDePrueba.Desarrollo, NullLogger.Instance);
    }
}
