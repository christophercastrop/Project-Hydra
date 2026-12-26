using System.Text.RegularExpressions;
using CaeManager.Infrastructure.DependencyInjection;
using CaeManager.Infrastructure.Identity;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// <c>IdentidadParaUnaDecision</c> da a un ámbito sin sesión el usuario que tomó una decisión. Quien la abra actúa como esa
/// persona, así que cada llamador se añade aquí a propósito. Mide el texto de <c>src</c> sin comentarios; no ve una llamada
/// por reflexión.
/// </summary>
public class IdentidadParaUnaDecisionTests
{
    private static readonly Regex Nombre = new(@"\b(?:Apertura)?IdentidadParaUnaDecision\b", RegexOptions.Compiled);
    private static readonly Regex Comentario = new(@"//[^\n]*|/\*[\s\S]*?\*/", RegexOptions.Compiled);

    [Fact]
    public void Solo_la_nombran_quien_la_define_quien_la_registra_y_quien_resuelve_el_usuario()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "src")))
            dir = dir.Parent;
        dir.Should().NotBeNull("control: el escaneo encuentra src");

        var ficheros = Directory.EnumerateFiles(Path.Combine(dir!.FullName, "src"), "*", SearchOption.AllDirectories)
            .Where(f => Path.GetExtension(f) is ".cs" or ".razor"
                        && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                        && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .Where(f => Nombre.IsMatch(Comentario.Replace(File.ReadAllText(f), string.Empty)))
            .Select(f => Path.GetFileName(f))
            .ToList();

        ficheros.Order(StringComparer.Ordinal).Should().Equal(
            "AplicacionDecisionesInboundHostedService.cs", "CurrentUserService.cs", "IdentidadParaUnaDecision.cs", "InfrastructureServiceCollectionExtensions.cs");
    }

    [Fact]
    public void El_instrumento_ve_los_dos_tipos_y_no_los_comentarios()
    {
        Nombre.IsMatch("ambito.GetRequiredService<AperturaIdentidadParaUnaDecision>()").Should().BeTrue();
        Nombre.IsMatch("IdentidadParaUnaDecision identidad").Should().BeTrue();
        Nombre.IsMatch(Comentario.Replace("// ver IdentidadParaUnaDecision", string.Empty)).Should().BeFalse();
    }

    [Theory]
    [InlineData(typeof(IdentidadParaUnaDecision))]
    [InlineData(typeof(AperturaIdentidadParaUnaDecision))]
    public void Se_registra_una_vez_y_por_ambito(Type tipo)
    {
        var configuracion = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:CaeManagerDb"] = "Host=localhost;Database=no_se_conecta;Username=x;Password=x",
            ["ConnectionStrings:CaeManagerDbRuntime"] = "Host=localhost;Database=no_se_conecta;Username=x;Password=x",
            ["DataProtection:PermitirClavesSinCifrar"] = "true",
        }).Build();
        var servicios = new ServiceCollection();
        servicios.AddSingleton<IConfiguration>(configuracion);
        servicios.AddInfrastructure(configuracion, new EntornoDeProduccion());

        servicios.Where(d => d.ServiceType == tipo).Should().ContainSingle()
            .Which.Lifetime.Should().Be(ServiceLifetime.Scoped, "una identidad abierta no puede salir de su ámbito");
    }

    private sealed class EntornoDeProduccion : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Production;
        public string ApplicationName { get; set; } = "CaeManager.Web";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
