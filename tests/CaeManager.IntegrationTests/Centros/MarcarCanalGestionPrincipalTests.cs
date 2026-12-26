using CaeManager.Application.Centros.Commands.MarcarCanalGestionPrincipal;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Empresas;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Centros;

public class MarcarCanalGestionPrincipalTests : IAsyncLifetime
{
    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly TenantActualAmbiental _tenant = new() { TenantId = Guid.NewGuid() };

    public async Task InitializeAsync()
    {
        await using var contexto = CrearContexto();
        await contexto.Database.MigrateAsync();
    }

    public async Task DisposeAsync() => await BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);

    private CaeManagerDbContext CrearContexto()
    {
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(_tenant))
            .Options;
        return new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), _tenant);
    }

    [Fact]
    public async Task El_centro_puede_alternar_su_acceso_principal_en_ambos_sentidos()
    {
        await using var siembra = CrearContexto();
        var titular = Empresa.CrearComoCliente("Empresa titular de prueba", "B12345674", false, null, null);
        var empresa = new Empresa("Empresa de prueba", "B87654323");
        siembra.Empresas.AddRange(titular, empresa);
        await siembra.SaveChangesAsync();
        var centro = new Centro(titular.Id, empresa.Id, "Planta de prueba");
        siembra.Centros.Add(centro);
        await siembra.SaveChangesAsync();
        var canales = new[]
        {
            CanalGestionDocumental.PorEmail(centro.Id, "Acceso A", "a@example.test", null),
            CanalGestionDocumental.PorEmail(centro.Id, "Acceso B", "b@example.test", null)
        }.OrderBy(c => c.Id).ToArray();
        canales[0].MarcarComoPrincipal();
        siembra.CanalesGestionDocumental.AddRange(canales);
        await siembra.SaveChangesAsync();

        foreach (var elegido in new[] { canales[1].Id, canales[0].Id })
        {
            await using var contexto = CrearContexto();
            var handler = new MarcarCanalGestionPrincipalCommandHandler(
                new CanalGestionDocumentalRepository(contexto), new AlcanceDatosServiceFalso(), contexto,
                new TransaccionDeComando(contexto));
            var resultado = await handler.Handle(new MarcarCanalGestionPrincipalCommand(elegido), default);

            resultado.EsExitoso.Should().BeTrue();
            var principales = await contexto.CanalesGestionDocumental
                .Where(c => c.CentroId == centro.Id && c.EsPrincipal).Select(c => c.Id).ToListAsync();
            principales.Should().Equal(elegido);
        }
    }
}
