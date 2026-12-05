using CaeManager.Application.Common;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.MultiTenancy;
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

/// <summary>
/// <b>Lo que acota la siembra de volumen de Inbound cuando el Tenant no es suyo</b>, en una base aparte: un Tenant que ya se
/// llama como uno de los suyos (el Tenant TCE o un Tenant TEC) y no lleva el marcador de datos de demo podría ser real. La
/// siembra se niega antes de escribir una sola cuenta ni aprovisionar un solo Tenant, y la retirada de Tenants de demo aplica la
/// misma regla y tampoco lo retira.
/// </summary>
public sealed class InboundVolumenSeederMarcadorTests : IAsyncLifetime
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

    [Theory]
    [InlineData(InboundVolumenSeeder.NombreTenantTce)]
    [InlineData(InboundVolumenSeeder.NombreTenantTec1)]
    [InlineData(InboundVolumenSeeder.NombreTenantTec7)]
    public async Task Un_Tenant_con_el_nombre_de_la_siembra_y_sin_marcador_hace_lanzar_a_la_siembra_antes_de_escribir_y_no_se_retira(string nombre)
    {
        using var ambito = _arnes.Servicios.CreateScope();
        var sp = ambito.ServiceProvider;
        await using var bootstrap = sp.GetRequiredService<FabricaContextoDeBootstrap>().Crear();

        // Un Tenant que se llama como uno de la siembra pero no lleva el marcador de datos de demo.
        var ajeno = new Tenant(nombre, PerfilVocabularioTenant.ClienteDirecto);
        using (AmbitoTenantExplicito.Establecer(ajeno.Id))
        {
            bootstrap.Tenants.Add(ajeno);
            await bootstrap.SaveChangesAsync();
        }

        var siembra = () => InboundVolumenSeeder.SeedAsync(
            sp.GetRequiredService<CaeManagerDbContext>(), sp.GetRequiredService<UserManager<ApplicationUser>>(),
            sp.GetRequiredService<IUserStore<ApplicationUser>>(), new AlmacenDeSiembraInboundEnMemoria(), _configuracion,
            EntornoDePrueba.Desarrollo, NullLogger.Instance);
        await siembra.Should().ThrowAsync<InvalidOperationException>().WithMessage("*sin el marcador de datos de demo*");

        await using var lectura = sp.GetRequiredService<FabricaContextoDeBootstrap>().Crear();
        (await lectura.Users.IgnoreQueryFilters().CountAsync(u => u.Email!.EndsWith(".volumen.inbound@caemanager.local")))
            .Should().Be(0, "la siembra se niega antes de crear ninguna cuenta");
        (await lectura.Tenants.CountAsync(t => InboundVolumenSeeder.NombresTenants.Contains(t.Nombre))).Should().Be(1,
            "ni siquiera aprovisiona los demás Tenants de la siembra");

        // La retirada aplica la misma regla: un Tenant con el nombre de la siembra pero sin marcador podría ser real.
        var retirada = () => RetiradaTenantDemoService.ValidarTenantRetirableAsync(sp.GetRequiredService<CaeManagerDbContext>(), ajeno.Id);
        await retirada.Should().ThrowAsync<InvalidOperationException>().WithMessage("*NO lleva el marcador de datos de demo*");
    }
}
