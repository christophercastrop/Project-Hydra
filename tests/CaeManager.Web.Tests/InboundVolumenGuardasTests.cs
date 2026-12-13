using System.Reflection;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence.Seed;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// Las guardas de seguridad de la siembra de volumen de Inbound que no tocan la base: siembra miles de filas con la contraseña
/// pública de la demo local, así que solo corre en Development y con sus dos claves, y la retirada de Tenants de demo conoce
/// sus ocho nombres y exige el marcador de datos de demo. La negativa ante un Tenant que ya se llama como uno de ellos y no lleva
/// el marcador, y la retirada que de verdad lo rechaza, las prueba <c>InboundVolumenSeederMarcadorTests</c> en la suite de
/// integración; que la guarda esté dentro de <c>SeedAsync</c> antes de la primera escritura y que <c>Program.cs</c> la invoque
/// antes de sembrar, <c>InboundVolumenSoloConSuGuardaTests</c> en Architecture.Tests.
/// </summary>
public class InboundVolumenGuardasTests
{
    private static IConfiguration Configuracion(bool datosPrueba, bool volumen) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DatosPrueba:Activo"] = datosPrueba.ToString(),
            [InboundVolumenSeeder.ClaveConfiguracion] = volumen.ToString(),
        }).Build();

    [Theory]
    [InlineData("Production", true, true, true)]
    [InlineData("Staging", true, true, true)]
    [InlineData("Development", true, true, false)]
    [InlineData("Production", false, true, false)]
    [InlineData("Production", true, false, false)]
    public void La_guarda_rechaza_todo_entorno_que_no_sea_Development_y_es_inerte_sin_las_dos_claves(
        string entorno, bool datosPrueba, bool volumen, bool debeLanzar)
    {
        var llamada = () => InboundVolumenSeeder.RechazarFueraDeDevelopment(Configuracion(datosPrueba, volumen), new Entorno(entorno));

        if (debeLanzar)
            llamada.Should().Throw<InvalidOperationException>().WithMessage("*solo puede activarse en Development*");
        else
            llamada.Should().NotThrow();
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    public async Task Fuera_de_Development_la_siembra_lanza_antes_de_tocar_nada(string entorno)
    {
        // Con el contexto, el gestor de usuarios y el almacén de usuarios nulos: cualquier acceso a ellos antes de rechazar el
        // entorno sería una NullReferenceException y no la negativa.
        var siembra = () => InboundVolumenSeeder.SeedAsync(
            dbContext: null!, userManager: null!, userStore: null!, almacen: null!, Configuracion(true, true), new Entorno(entorno),
            NullLogger.Instance);

        await siembra.Should().ThrowAsync<InvalidOperationException>().WithMessage("*solo puede activarse en Development*");

        var participantes = () => ParticipanteTecDemoSeeder.SeedVolumenAsync(
            dbContextBootstrap: null!, Configuracion(true, true), new Entorno(entorno), NullLogger.Instance);
        await participantes.Should().ThrowAsync<InvalidOperationException>().WithMessage("*solo puede activarse en Development*");
    }

    [Theory]
    [InlineData("Production", false, true)]
    [InlineData("Production", true, false)]
    [InlineData("Development", false, true)]
    [InlineData("Development", true, false)]
    public async Task Sin_las_dos_claves_la_siembra_es_inerte_en_cualquier_entorno(string entorno, bool datosPrueba, bool volumen)
    {
        var resultado = default(ResultadoSiembraVolumenInbound);
        var siembra = async () => resultado = await InboundVolumenSeeder.SeedAsync(
            dbContext: null!, userManager: null!, userStore: null!, almacen: null!, Configuracion(datosPrueba, volumen), new Entorno(entorno),
            NullLogger.Instance);

        await siembra.Should().NotThrowAsync();
        resultado.Should().BeNull("inerte: no devuelve nada ni toca la base");

        var participantes = () => ParticipanteTecDemoSeeder.SeedVolumenAsync(
            dbContextBootstrap: null!, Configuracion(datosPrueba, volumen), new Entorno(entorno), NullLogger.Instance);
        await participantes.Should().NotThrowAsync();
    }

    // La línea Inbound del Tenant TCE de volumen, con el rol propietario (DECISION_LOG 2026-12-05, opción (a)): solo en
    // Development y con las dos claves. El marcador de demo y la fila escrita los prueba LineaInboundVolumenSeederTests en la
    // suite de integración.

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    public async Task Fuera_de_Development_la_linea_Inbound_de_volumen_lanza_antes_de_tocar_la_base(string entorno)
    {
        // Con el contexto de bootstrap nulo: cualquier acceso a él antes de rechazar el entorno sería una NullReferenceException.
        var linea = () => LineaInboundDemoSeeder.SeedVolumenAsync(
            dbContextBootstrap: null!, Configuracion(true, true), new Entorno(entorno), NullLogger.Instance);

        await linea.Should().ThrowAsync<InvalidOperationException>().WithMessage("*solo puede activarse en Development*");
    }

    [Theory]
    [InlineData("Production", false, true)]
    [InlineData("Production", true, false)]
    [InlineData("Development", false, true)]
    [InlineData("Development", true, false)]
    [InlineData("Development", false, false)]
    public async Task Sin_las_dos_claves_la_linea_Inbound_de_volumen_es_inerte_en_cualquier_entorno(string entorno, bool datosPrueba, bool volumen)
    {
        var linea = () => LineaInboundDemoSeeder.SeedVolumenAsync(
            dbContextBootstrap: null!, Configuracion(datosPrueba, volumen), new Entorno(entorno), NullLogger.Instance);

        await linea.Should().NotThrowAsync("inerte: no toca la base, que aquí es nula");
    }

    [Fact]
    public async Task Sin_la_clave_de_volumen_la_linea_es_inerte_aunque_este_activa_la_de_la_siembra_Inbound()
    {
        // Las claves de la siembra Inbound no abren la línea del Tenant TCE de volumen: cada línea, sus dos claves.
        var configuracion = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DatosPrueba:Activo"] = "true",
            [InboundDemoSeeder.ClaveConfiguracion] = "true",
        }).Build();

        var linea = () => LineaInboundDemoSeeder.SeedVolumenAsync(
            dbContextBootstrap: null!, configuracion, new Entorno("Development"), NullLogger.Instance);

        await linea.Should().NotThrowAsync("inerte: no toca la base, que aquí es nula");
    }

    [Fact]
    public async Task En_Development_con_las_dos_claves_la_linea_Inbound_de_volumen_si_llega_a_leer_la_base()
    {
        // Control del instrumento: las pruebas de arriba pasarían también si la línea cerrara todas las puertas. Con el entorno
        // y las dos claves pasa de las guardas y usa el contexto, que aquí es nulo.
        var linea = () => LineaInboundDemoSeeder.SeedVolumenAsync(
            dbContextBootstrap: null!, Configuracion(true, true), new Entorno("Development"), NullLogger.Instance);

        await linea.Should().ThrowAsync<NullReferenceException>();
    }

    [Fact]
    public void La_retirada_de_Tenants_de_demo_enumera_los_ocho_nombres_y_les_exige_el_marcador()
    {
        var exigenMarcador = typeof(RetiradaTenantDemoService)
            .GetMethod("ExigenMarcador", BindingFlags.NonPublic | BindingFlags.Static)!;

        InboundVolumenSeeder.NombresTenants.Should().HaveCount(8);
        foreach (var nombre in InboundVolumenSeeder.NombresTenants)
        {
            RetiradaTenantDemoService.NombresTenantsDeDemo.Should().Contain(nombre, "la retirada solo borra lo que enumera");
            ((bool)exigenMarcador.Invoke(null, [nombre])!).Should().BeTrue(
                $"«{nombre}» podría ser el nombre de un Tenant real: sin el marcador de datos de demo no se retira");
        }

        ((bool)exigenMarcador.Invoke(null, ["Un Tenant cualquiera"])!).Should().BeFalse("control: el marcador no se exige a cualquier nombre");
    }

    [Fact]
    public void Cada_nombre_de_Tenant_TEC_es_su_constante_literal_y_la_razon_social_de_su_Empresa_contratista()
    {
        var constantes = typeof(InboundVolumenSeeder)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral && f.Name.StartsWith("NombreTenantTec", StringComparison.Ordinal))
            .OrderBy(f => f.Name, StringComparer.Ordinal)
            .Select(f => (string)f.GetRawConstantValue()!)
            .ToList();

        constantes.Should().HaveCount(PerfilVolumenInbound.TenantsTec);
        for (var i = 0; i < PerfilVolumenInbound.TenantsTec; i++)
        {
            InboundVolumenSeeder.NombreTenantTec(i).Should().Be(constantes[i], $"el Tenant TEC {i + 1} se llama como su constante");
            InboundVolumenSeeder.NombreTenantTec(i).Should().Be($"{InboundVolumenSeeder.RazonSocialDeTec(i)} (Inbound volumen)");
        }

        InboundVolumenSeeder.NombresTenants.Should().Equal(new[] { InboundVolumenSeeder.NombreTenantTce }.Concat(constantes));
    }

    private sealed class Entorno(string nombre) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = nombre;
        public string ApplicationName { get; set; } = "CaeManager.Web.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
