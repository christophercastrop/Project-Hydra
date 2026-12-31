using CaeManager.Infrastructure.FileStorage;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace CaeManager.IntegrationTests.Tenants;

public class ConfiguracionClamdTests
{
    [Theory]
    [InlineData("Plazo", "00:00:00")]
    [InlineData("Plazo", "00:05:01")]
    [InlineData("Puerto", "0")]
    [InlineData("Puerto", "65536")]
    [InlineData("SocketUnix", "relativo")]
    [InlineData("SocketUnix", "/a\0b")]
    public void Rechaza_el_valor_invalido_al_configurar_el_motor(string clave, string valor)
    {
        var configuracion = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [clave] = valor }).Build();

        var error = Assert.Throws<InvalidOperationException>(() => new AnalizadorAntivirusClamd(configuracion));

        Assert.Contains($"AlmacenamientoArchivos:Clamd:{clave}", error.Message);
    }
}
