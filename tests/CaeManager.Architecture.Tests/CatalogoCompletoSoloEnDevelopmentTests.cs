using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// D7 (DECISION_LOG 2026-11-17, con la excepción del certificado de aptitud del 2026-12-19): los tipos de documento de salud
/// existen solo en Development. Staging arranca como Production, así que lo que cuenta es la condición del código y no la
/// intención de la siembra. El catálogo completo solo se copia donde la condición es Development.
/// </summary>
public class CatalogoCompletoSoloEnDevelopmentTests
{
    private const string Semilla = "CaeManager.Infrastructure/Persistence/Seed/";

    /// <summary>Cada llamada a la copia completa, con el texto que la hace segura.</summary>
    private static readonly Dictionary<string, string> LlamadasPermitidas = new(StringComparer.Ordinal)
    {
        // La que filtra: de ella sale el catálogo sin los demás tipos de salud.
        [Semilla + "TipoDocumentoSeedData.cs"] = @"var copias = CrearCopiasParaTenant\(\)\.ToList\(\);\s*var quedan",
        // Decide cada siembra con sinTiposDeSalud, que no tiene valor por defecto.
        [Semilla + "DelegacionDemoSeeder.cs"] = @"sinTiposDeSalud\s*\?\s*TipoDocumentoSeedData\.CrearCopiasSinTiposDeSaludSalvoAptitud\(\)\s*:\s*TipoDocumentoSeedData\.CrearCopiasParaTenant\(\)",
        [Semilla + "SegundoTenantSeeder.cs"] = @"entorno\.IsDevelopment\(\)\s*\?\s*TipoDocumentoSeedData\.CrearCopiasParaTenant\(\)",
        // No siembra: lee qué tipos vencen solos, en memoria.
        [Semilla + "PilotoOutboundPerfiles.cs"] = @"foreach \(var tipo in TipoDocumentoSeedData\.CrearCopiasParaTenant\(\)\)\s*vencen\.TryAdd\(",
    };

    [Fact]
    public void La_copia_completa_del_catalogo_solo_se_usa_donde_la_condicion_es_Development()
    {
        var fuentes = Fuentes();
        var llamadas = fuentes
            .Select(f => (f.Ruta, f.Texto, Veces: Regex.Count(f.Texto, @"(?<!IEnumerable<TipoDocumento> )\bCrearCopiasParaTenant\(")))
            .Where(f => f.Veces > 0).ToList();

        llamadas.Select(f => f.Ruta).Should().BeEquivalentTo(LlamadasPermitidas.Keys);
        foreach (var (ruta, texto, veces) in llamadas)
        {
            veces.Should().Be(1, $"{ruta} tiene una sola llamada revisada");
            Regex.IsMatch(texto, LlamadasPermitidas[ruta]).Should().BeTrue($"{ruta} dejó de cumplir la condición revisada");
        }
    }

    [Fact]
    public void Cada_siembra_decide_los_tipos_de_salud_por_el_entorno_o_los_quita_siempre()
    {
        // InboundVolumenSeeder se niega a correr fuera de Development; InboundDemoSeeder recibe la decisión de quien lo lanza.
        // Cada llamada lleva el argumento con nombre y con el valor entero: ni por posición ni como parte de otra condición.
        var llamadas = Fuentes()
            .SelectMany(f => LlamadaAprovisionar().Matches(f.Texto).Select(m => (f.Ruta, Valor: ValorSinTiposDeSalud(m.Groups["args"].Value))))
            .ToList();

        Fuentes().Sum(f => Regex.Count(f.Texto, @"(?<!Task<Guid> )\bAprovisionarTenantAsync\b"))
            .Should().Be(llamadas.Count, "toda mención del método es una llamada que esta prueba sabe leer");
        llamadas.Should().HaveCountGreaterThan(10, "control: las siembras pasan por aquí");
        llamadas.Where(l => l.Valor is not ("true" or "!entorno.IsDevelopment()"))
            .Should().BeEquivalentTo(new[]
            {
                (Semilla + "InboundDemoSeeder.cs", "parametros.SinTiposDeSalud"),
                (Semilla + "InboundVolumenSeeder.cs", "false"),
            });
        foreach (var siembra in new[] { "InboundDemoSeeder.cs", "InboundVolumenSeeder.cs" })
            Fuentes().Single(f => f.Ruta == Semilla + siembra).Texto.Should().Contain("RechazarFueraDeDevelopment(configuration, entorno);", siembra);
    }

    [Theory]
    [InlineData("db, esOperadorCaeExterno: true, sinTiposDeSalud: true", "true")]
    [InlineData("db, sinTiposDeSalud: !entorno.IsDevelopment(), marcarComoDemo: true", "!entorno.IsDevelopment()")]
    [InlineData("db, sinTiposDeSalud: !entorno.IsDevelopment() && otra", "(sin leer)")]
    [InlineData("db, sinTiposDeSalud: !entorno.IsDevelopment() || Otra(1, 2)", "(sin leer)")]
    [InlineData("db, false, false", "(sin leer)")]
    public void El_detector_solo_acepta_el_argumento_con_nombre_y_valor_entero(string argumentos, string esperado) =>
        ValorSinTiposDeSalud(argumentos).Should().Be(esperado);

    private static string ValorSinTiposDeSalud(string argumentos) =>
        Regex.Match(argumentos, @"\bsinTiposDeSalud:\s*(?<valor>[\w!.]+(?:\(\))?)\s*(?:,|$)") is { Success: true } m
            ? m.Groups["valor"].Value : "(sin leer)";

    /// <summary>Una llamada con sus argumentos, con hasta dos niveles de paréntesis dentro.</summary>
    private static Regex LlamadaAprovisionar() =>
        new(@"(?<!Task<Guid> )\bAprovisionarTenantAsync\((?<args>(?:[^()]|\((?:[^()]|\([^()]*\))*\))*)\)");

    private static List<(string Ruta, string Texto)> Fuentes()
    {
        var src = Path.Combine(RaizDelRepositorio(), "src");
        return [.. Directory.EnumerateFiles(Path.Combine(src, "CaeManager.Infrastructure"), "*.cs", SearchOption.AllDirectories)
            .Concat(Directory.EnumerateFiles(Path.Combine(src, "CaeManager.Web"), "*.cs", SearchOption.AllDirectories))
            .Select(f => (Ruta: Path.GetRelativePath(src, f).Replace('\\', '/'), Fichero: f))
            .Where(f => !f.Ruta.Contains("/obj/", StringComparison.Ordinal) && !f.Ruta.Contains("/bin/", StringComparison.Ordinal))
            .Select(f => (f.Ruta, Regex.Replace(File.ReadAllText(f.Fichero), @"^[ \t]*//.*$", string.Empty, RegexOptions.Multiline)))];
    }

    private static string RaizDelRepositorio()
    {
        var carpeta = new DirectoryInfo(AppContext.BaseDirectory);
        while (carpeta is not null && !File.Exists(Path.Combine(carpeta.FullName, "CaeManager.slnx")))
            carpeta = carpeta.Parent;
        return carpeta?.FullName ?? throw new InvalidOperationException("No se encontró la raíz del repositorio.");
    }
}
