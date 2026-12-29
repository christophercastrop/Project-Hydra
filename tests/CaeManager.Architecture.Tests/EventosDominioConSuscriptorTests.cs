using System.Reflection;
using System.Runtime.CompilerServices;
using CaeManager.Application.BandejaSalida;
using CaeManager.Application.Inbound.ContratosAcceso.Cumplimiento;
using CaeManager.Application.Inbound.ContratosAcceso.Eventos;
using CaeManager.Infrastructure.DependencyInjection;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// Todo tipo de hecho declarado tiene, en la composición de producción, un suscriptor que lo atiende: sin él, el despachador
/// lo aplaza y acaba en Fallido. Los tipos de un <see cref="IEventoDominio"/> son sus constantes <c>Tipo…</c>; también las
/// llevan ahí los que solo registra un disparador de la base (<see cref="RecalcularCumplimientoInbound.TipoVigencia"/>).
/// </summary>
public class EventosDominioConSuscriptorTests
{
    [Fact]
    public void Cada_tipo_de_evento_declarado_tiene_un_suscriptor_registrado()
    {
        var eventos = Eventos();
        // Control del instrumento: si el escaneo o la composición no vieran nada, un verde no diría nada.
        eventos.Should().Contain(typeof(ContratoAccesoFinalizado)).And.Contain(typeof(RecalcularCumplimientoInbound));
        eventos.SelectMany(TiposDeclarados).Should().OnlyHaveUniqueItems().And.Contain(RecalcularCumplimientoInbound.TipoVigencia);
        var suscriptores = Suscriptores();
        suscriptores.Select(s => s.Nombre).Should().NotBeEmpty().And.OnlyHaveUniqueItems("el nombre es la clave de su marca");

        SinSuscriptor(eventos.SelectMany(TiposDeclarados), suscriptores).Should().BeEmpty(
            "un hecho que nadie atiende no se entrega: registra su suscriptor en AddInfrastructure en el mismo cambio");
    }

    [Fact]
    public void El_tipo_que_registra_cada_evento_es_una_de_sus_constantes()
    {
        // Sin esto, un evento con el nombre escrito en la propiedad escaparía de la prueba de arriba.
        Eventos().Where(e => !TiposDeclarados(e).Contains(((IEventoDominio)SinConstruir(e)).Tipo)).Should().BeEmpty();
    }

    [Fact]
    public void Control_positivo_un_tipo_que_nadie_atiende_se_detecta() =>
        SinSuscriptor(["Pruebas.QueNadieAtiende"], Suscriptores()).Should().Equal("Pruebas.QueNadieAtiende");

    private static IEnumerable<string> SinSuscriptor(
        IEnumerable<string> tipos, IReadOnlyCollection<ISuscriptorEventoBandejaSalida> suscriptores) =>
        tipos.Where(t => !suscriptores.Any(s => s.Atiende(t)));

    private static List<Type> Eventos() =>
        new[]
        {
            typeof(CaeManager.Domain.Common.EntidadConTenant).Assembly,
            typeof(IEventoDominio).Assembly,
            typeof(CaeManager.Infrastructure.BandejaSalida.BandejaSalidaEventos).Assembly,
            typeof(CaeManager.Web.Features.AsistenteIa.DisponibilidadAsistente).Assembly,
        }
        .SelectMany(a => a.GetTypes())
        .Where(t => typeof(IEventoDominio).IsAssignableFrom(t) && t is { IsAbstract: false, IsInterface: false })
        .ToList();

    private static IEnumerable<string> TiposDeclarados(Type evento) =>
        evento.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.FlattenHierarchy)
            .Where(c => c is { IsLiteral: true } && c.FieldType == typeof(string) && c.Name.StartsWith("Tipo", StringComparison.Ordinal))
            .Select(c => (string)c.GetRawConstantValue()!);

    /// <summary>
    /// Los que registra <c>AddInfrastructure</c>, sin construir sus dependencias: <c>Nombre</c> y <c>Atiende</c> son constantes
    /// de cada clase. Uno registrado con fábrica o instancia no tiene <c>ImplementationType</c> y falla aquí.
    /// </summary>
    private static List<ISuscriptorEventoBandejaSalida> Suscriptores()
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

        return servicios.Where(d => d.ServiceType == typeof(ISuscriptorEventoBandejaSalida))
            .Select(d => (ISuscriptorEventoBandejaSalida)SinConstruir(d.ImplementationType!))
            .ToList();
    }

    private static object SinConstruir(Type tipo) => RuntimeHelpers.GetUninitializedObject(tipo);

    private sealed class EntornoDeProduccion : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Production;
        public string ApplicationName { get; set; } = "CaeManager.Web";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
