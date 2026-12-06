using CaeManager.Infrastructure.Persistence.Seed;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// El marcador de Tenant TEC participante de la siembra Inbound de Development, sin base de datos: las puertas que lo dejan
/// inerte, la que lo rechaza fuera de Development y la lista cerrada de Tenants que lo reciben. Lo que escribe de verdad, con
/// el rol propietario y contra el trigger <c>proteger_es_participante_tec</c>, lo fijan <c>InboundDemoSeederTests</c> e
/// <c>InboundDemoAdministrativaTests</c> de la suite de integración.
/// </summary>
public class ParticipanteTecDemoSeederTests
{
    private static IConfiguration Configuracion(bool datosPrueba, bool inbound) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DatosPrueba:Activo"] = datosPrueba ? "true" : "false",
            [InboundDemoSeeder.ClaveConfiguracion] = inbound ? "true" : "false",
        }).Build();

    private static IHostEnvironment Entorno(string nombre) => new HostingEnvironment { EnvironmentName = nombre };

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    public async Task Con_las_dos_claves_fuera_de_Development_lanza_antes_de_tocar_la_base(string entorno)
    {
        // El contexto es null: si la guarda no lanzara antes, tocarlo daría NullReferenceException, no este mensaje.
        var siembra = () => ParticipanteTecDemoSeeder.SeedAsync(
            dbContextBootstrap: null!, Configuracion(datosPrueba: true, inbound: true), Entorno(entorno), NullLogger.Instance);

        await siembra.Should().ThrowAsync<InvalidOperationException>().WithMessage("*solo puede activarse en Development*");
    }

    [Theory]
    [InlineData("Development", false, true)]
    [InlineData("Development", true, false)]
    [InlineData("Development", false, false)]
    [InlineData("Production", true, false)]
    [InlineData("Production", false, false)]
    public async Task Sin_las_dos_claves_es_inerte(string entorno, bool datosPrueba, bool inbound)
    {
        var siembra = () => ParticipanteTecDemoSeeder.SeedAsync(
            dbContextBootstrap: null!, Configuracion(datosPrueba, inbound), Entorno(entorno), NullLogger.Instance);

        await siembra.Should().NotThrowAsync();
    }

    [Fact]
    public async Task En_Development_con_las_dos_claves_si_llega_a_leer_la_base()
    {
        // Control del instrumento: las pruebas de arriba pasan también si las guardas cerraran todas las puertas.
        var siembra = () => ParticipanteTecDemoSeeder.SeedAsync(
            dbContextBootstrap: null!, Configuracion(datosPrueba: true, inbound: true), Entorno("Development"), NullLogger.Instance);

        await siembra.Should().ThrowAsync<NullReferenceException>();
    }

    [Fact]
    public void El_CIF_declarado_de_cada_Tenant_TEC_es_el_determinista_de_la_siembra()
    {
        foreach (var (nombreTenant, _, indice) in InboundDemoSeeder.TenantsTec)
            ParticipanteTecDemoSeeder.CifDeclaradoDe(nombreTenant).Should().Be(InboundDemoSeeder.CifDeTec(indice), nombreTenant);

        ParticipanteTecDemoSeeder.NombresTenantsTec.Select(ParticipanteTecDemoSeeder.CifDeclaradoDe).Should().OnlyHaveUniqueItems(
            "DM-5: un CIF por Tenant entre todos los Tenants");
        var tce = () => ParticipanteTecDemoSeeder.CifDeclaradoDe(InboundDemoSeeder.NombreTenantTce);
        tce.Should().Throw<InvalidOperationException>("el Tenant TCE no es un Tenant TEC de la siembra y no recibe CIF");
    }

    [Fact]
    public void Solo_marca_los_tres_Tenants_TEC_de_la_siembra_Inbound_y_nunca_el_Tenant_TCE()
    {
        ParticipanteTecDemoSeeder.NombresTenantsTec.Should().BeEquivalentTo(
            [InboundDemoSeeder.NombreTenantMoncayo, InboundDemoSeeder.NombreTenantRibera, InboundDemoSeeder.NombreTenantSomontano]);
        ParticipanteTecDemoSeeder.NombresTenantsTec.Should().NotContain(InboundDemoSeeder.NombreTenantTce);
        ParticipanteTecDemoSeeder.NombresTenantsTec.Should().BeSubsetOf(InboundDemoSeeder.NombresTenants,
            "solo Tenants de la siembra Inbound, que la retirada de demo reconoce");
    }
}
