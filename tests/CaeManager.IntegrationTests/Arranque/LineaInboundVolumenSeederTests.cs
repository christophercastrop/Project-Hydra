using CaeManager.Domain.Comercial;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Seed;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CaeManager.IntegrationTests.Arranque;

/// <summary>
/// <b>La línea Inbound del Tenant TCE de la siembra de volumen, con el rol propietario</b> (DECISION_LOG 2026-12-05, opción (a):
/// solo en Development, con el marcador de demo y detrás de las dos claves), en una base aparte por test. Con todo presente, la
/// línea queda contratada para ese Tenant, y solo para él; sin el Tenant o sin su marcador de datos de demo no se escribe nada.
/// El entorno y las dos claves, que se rechazan antes de tocar la base, los prueba <c>InboundVolumenGuardasTests</c>; la
/// composición con la siembra de volumen entera, <c>InboundVolumenFixture</c>.
/// </summary>
public sealed class LineaInboundVolumenSeederTests : IAsyncLifetime
{
    private ArnesDeArranqueRuntime _arnes = null!;
    private IConfiguration _configuracion = null!;

    public async Task InitializeAsync()
    {
        _arnes = await ArnesDeArranqueRuntime.CrearAsync(datosDePruebaActivos: true);
        _configuracion = new ConfigurationBuilder()
            .AddConfiguration(_arnes.Servicios.GetRequiredService<IConfiguration>())
            .AddInMemoryCollection(new Dictionary<string, string?> { [InboundVolumenSeeder.ClaveConfiguracion] = "true" })
            .Build();
    }

    public Task DisposeAsync() => _arnes.DisposeAsync().AsTask();

    [Fact]
    public async Task Con_Development_las_dos_claves_y_el_marcador_la_linea_queda_contratada_solo_para_el_Tenant_TCE_de_volumen()
    {
        _configuracion.GetValue<bool>("DatosPrueba:Activo").Should().BeTrue("control positivo: el arnés activa DatosPrueba:Activo");

        using var ambito = _arnes.Servicios.CreateScope();
        var fabrica = ambito.ServiceProvider.GetRequiredService<FabricaContextoDeBootstrap>();

        var tce = await SembrarTenantAsync(fabrica, InboundVolumenSeeder.NombreTenantTce, conMarcador: true);
        var tec = await SembrarTenantAsync(fabrica, InboundVolumenSeeder.NombreTenantTec1, conMarcador: true);
        var filasAntes = await ContarFilasAsync(fabrica);

        await using (var bootstrap = fabrica.Crear())
            await LineaInboundDemoSeeder.SeedVolumenAsync(bootstrap, _configuracion, EntornoDePrueba.Desarrollo, NullLogger.Instance);

        await using (var lectura = fabrica.Crear())
        {
            var lineas = await lectura.ProductosContratados.IgnoreQueryFilters().Where(p => p.TenantId == tce).ToListAsync();
            lineas.Should().ContainSingle().Which.Should().Match<ProductoContratado>(p =>
                p.Linea == LineaProductoContratado.Inbound && p.Estado == EstadoProductoContratado.Vigente
                && p.PagadorStripeCustomerId == LineaInboundDemoSeeder.PagadorVolumen && p.DeclaraSoloInbound);

            (await lectura.ProductosContratados.IgnoreQueryFilters().CountAsync(p => p.TenantId == tec))
                .Should().Be(0, "el Tenant TEC de volumen no contrata la línea Inbound, aunque lleve el marcador de demo");
        }

        (await ContarFilasAsync(fabrica)).Should().Be(filasAntes + 1, "una sola fila, la del Tenant TCE de volumen");

        // Idempotente: otro arranque no la duplica.
        await using (var bootstrap = fabrica.Crear())
            await LineaInboundDemoSeeder.SeedVolumenAsync(bootstrap, _configuracion, EntornoDePrueba.Desarrollo, NullLogger.Instance);

        (await ContarFilasAsync(fabrica)).Should().Be(filasAntes + 1, "una segunda pasada no escribe nada");
    }

    [Fact]
    public async Task Sin_el_marcador_de_datos_de_demo_la_linea_de_volumen_lanza_y_no_escribe()
    {
        using var ambito = _arnes.Servicios.CreateScope();
        var fabrica = ambito.ServiceProvider.GetRequiredService<FabricaContextoDeBootstrap>();

        // Un Tenant que se llama como el TCE de volumen pero no lleva el marcador de datos de demo: podría ser real.
        var ajeno = await SembrarTenantAsync(fabrica, InboundVolumenSeeder.NombreTenantTce, conMarcador: false);
        var filasAntes = await ContarFilasAsync(fabrica);

        await using (var bootstrap = fabrica.Crear())
        {
            var linea = () => LineaInboundDemoSeeder.SeedVolumenAsync(bootstrap, _configuracion, EntornoDePrueba.Desarrollo, NullLogger.Instance);
            await linea.Should().ThrowAsync<InvalidOperationException>().WithMessage("*marcador de datos de demo*");
        }

        await using var lectura = fabrica.Crear();
        (await lectura.ProductosContratados.IgnoreQueryFilters().CountAsync(p => p.TenantId == ajeno)).Should().Be(0);
        (await ContarFilasAsync(fabrica)).Should().Be(filasAntes, "no escribe ninguna fila");
    }

    [Fact]
    public async Task Sin_el_Tenant_TCE_de_volumen_la_linea_lanza_y_no_escribe()
    {
        using var ambito = _arnes.Servicios.CreateScope();
        var fabrica = ambito.ServiceProvider.GetRequiredService<FabricaContextoDeBootstrap>();
        var filasAntes = await ContarFilasAsync(fabrica);

        await using (var bootstrap = fabrica.Crear())
        {
            var linea = () => LineaInboundDemoSeeder.SeedVolumenAsync(bootstrap, _configuracion, EntornoDePrueba.Desarrollo, NullLogger.Instance);
            await linea.Should().ThrowAsync<InvalidOperationException>().WithMessage("*necesita el Tenant*");
        }

        (await ContarFilasAsync(fabrica)).Should().Be(filasAntes, "no escribe ninguna fila");
    }

    private static async Task<Guid> SembrarTenantAsync(FabricaContextoDeBootstrap fabrica, string nombre, bool conMarcador)
    {
        var tenant = new Tenant(nombre, PerfilVocabularioTenant.ClienteDirecto);
        if (conMarcador)
            tenant.MarcarDatosDemoCompletados();

        await using var bootstrap = fabrica.Crear();
        using (AmbitoTenantExplicito.Establecer(tenant.Id))
        {
            bootstrap.Tenants.Add(tenant);
            await bootstrap.SaveChangesAsync();
        }

        return tenant.Id;
    }

    private static async Task<int> ContarFilasAsync(FabricaContextoDeBootstrap fabrica)
    {
        await using var lectura = fabrica.Crear();
        return await lectura.ProductosContratados.IgnoreQueryFilters().CountAsync();
    }
}
