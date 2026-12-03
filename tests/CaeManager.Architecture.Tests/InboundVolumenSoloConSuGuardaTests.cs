using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// La siembra de volumen de Inbound (B-15) crea miles de filas con la contraseña pública de la demo local: solo puede correr en
/// Development. Este trinquete fija lo que hace que eso sea cierto sin ejecutar nada: quién la llama, que su guarda de
/// Development y la negativa ante un Tenant sin marcador estén dentro de <c>SeedAsync</c> antes de la primera escritura, que el
/// arranque invoque la guarda antes de cualquier siembra, y que la retirada de Tenants de demo del Núcleo enumere sus ocho
/// nombres como constantes (y no los lea en ejecución de la siembra, que es Composición). Mismo instrumento que
/// <see cref="InboundDemoSoloDesdeElModoCliTests"/>; el comportamiento (el entorno que lanza, el Tenant ajeno) lo prueban los
/// tests unitarios y de integración de la siembra.
/// </summary>
public class InboundVolumenSoloConSuGuardaTests
{
    private const string Siembra = "InboundVolumenSeeder";
    private const string FirmaSeedAsync = "public static async Task<ResultadoSiembraVolumenInbound?> SeedAsync(";

    private static readonly string[] Constantes =
    [
        "NombreTenantTce", "NombreTenantTec1", "NombreTenantTec2", "NombreTenantTec3",
        "NombreTenantTec4", "NombreTenantTec5", "NombreTenantTec6", "NombreTenantTec7",
    ];

    [Fact]
    public void Solo_Program_invoca_la_siembra_de_volumen()
    {
        var invocadores = FicherosDeCodigo()
            .Where(f => Path.GetFileName(f) != Siembra + ".cs" &&
                        Texto(f).Contains(Siembra + ".SeedAsync(", StringComparison.Ordinal))
            .Select(Relativa)
            .ToList();

        invocadores.Should().BeEquivalentTo(["src/CaeManager.Web/Program.cs"],
            "un hosted service, un endpoint o un seeder que la llamara sembraría miles de filas con la contraseña pública en un servidor real");
    }

    [Fact]
    public void SeedAsync_es_inerte_primero_despues_rechaza_el_entorno_y_despues_el_Tenant_ajeno_y_solo_entonces_escribe()
    {
        var cuerpo = SinComentarios(BloqueDe(Texto(Path.Combine(Seed(), Siembra + ".cs")), FirmaSeedAsync));

        var inerte = cuerpo.IndexOf("if (!EstaActiva(configuration))", StringComparison.Ordinal);
        var guarda = cuerpo.IndexOf("RechazarFueraDeDevelopment(configuration, entorno);", StringComparison.Ordinal);
        var ajeno = cuerpo.IndexOf("t.DatosDemoCompletadosEnUtc == null", StringComparison.Ordinal);

        inerte.Should().BeGreaterThan(-1, "control positivo: sin las dos claves la siembra no hace nada");
        guarda.Should().BeGreaterThan(inerte, "la guarda de Development va después de la inercia y antes de todo lo demás");
        ajeno.Should().BeGreaterThan(guarda, "control positivo: la negativa ante un Tenant con nombre de la siembra y sin marcador existe, y va tras la guarda");

        cuerpo.IndexOf("CredencialesDemo.Resolver(", StringComparison.Ordinal).Should().BeGreaterThan(guarda,
            "ni siquiera se resuelve la contraseña pública de la demo antes de rechazar el entorno");

        foreach (var escritura in new[]
                 {
                     "await TenantAsync(", "AmbitoTenantExplicito.Establecer(", "EnUnaTransaccionAsync(",
                     "SaveChangesAsync(", "Aprovisionamiento.", "ContratosPorNotasAsync(",
                 })
            cuerpo.IndexOf(escritura, StringComparison.Ordinal).Should().BeGreaterThan(ajeno,
                $"{escritura} no puede ir antes de la guarda de Development ni de la negativa ante un Tenant sin marcador");

        cuerpo.Should().Contain("throw new InvalidOperationException(", "la negativa lanza");
    }

    [Fact]
    public void La_guarda_lanza_en_todo_entorno_que_no_sea_Development()
    {
        var cuerpo = SinComentarios(BloqueDe(
            Texto(Path.Combine(Seed(), Siembra + ".cs")), "public static void RechazarFueraDeDevelopment("));

        cuerpo.Should().Contain("if (!EstaActiva(configuration))", "inerte sin las dos claves");
        cuerpo.Should().Contain("if (!entorno.IsDevelopment())", "Staging y Production, los dos, quedan fuera");
        cuerpo.Should().Contain("throw new InvalidOperationException(");
    }

    [Fact]
    public void Program_invoca_la_guarda_una_vez_antes_de_toda_siembra_de_arranque_y_la_siembra_una_vez_despues()
    {
        var program = Program();

        Regex.Count(program, Regex.Escape(Siembra + ".RechazarFueraDeDevelopment(")).Should().Be(1);
        Regex.Count(program, Regex.Escape(Siembra + ".SeedAsync(")).Should().Be(1);

        var guarda = program.IndexOf(Siembra + ".RechazarFueraDeDevelopment(app.Configuration, app.Environment);", StringComparison.Ordinal);
        var primeraSiembraDeArranque = program.IndexOf("IdentitySeeder.SeedAsync(", StringComparison.Ordinal);
        var siembra = program.IndexOf(Siembra + ".SeedAsync(", StringComparison.Ordinal);

        guarda.Should().BeGreaterThan(-1, "control positivo: el arranque la invoca con la configuración y el entorno de la aplicación");
        primeraSiembraDeArranque.Should().BeGreaterThan(-1, "control positivo: el instrumento ve la primera siembra de arranque");
        guarda.Should().BeLessThan(primeraSiembraDeArranque, "se rechaza el entorno antes de que el arranque escriba nada");
        siembra.Should().BeGreaterThan(guarda);
    }

    [Fact]
    public void La_retirada_de_Tenants_de_demo_del_Nucleo_enumera_las_ocho_constantes_y_no_lee_la_lista_de_la_siembra()
    {
        var retirada = SinComentarios(Texto(Path.Combine(
            RaizDelRepositorio(), "src", "CaeManager.Infrastructure", "MultiTenancy", "RetiradaTenantDemoService.cs")));

        retirada.Should().NotContain(Siembra + ".NombresTenants",
            "la lista se calcula en ejecución en un tipo de Composición: el Núcleo enumera las constantes, que se incrustan al compilar");
        foreach (var constante in Constantes)
            Regex.Count(retirada, Regex.Escape(Siembra + "." + constante) + @"\b").Should().Be(2,
                $"{constante} va en la allowlist y en la exigencia del marcador de datos de demo");
    }

    private static string SinComentarios(string codigo) =>
        Regex.Replace(Regex.Replace(codigo, @"/\*.*?\*/", string.Empty, RegexOptions.Singleline), @"//.*$", string.Empty, RegexOptions.Multiline);

    /// <summary>El cuerpo del bloque que empieza en la primera aparición de <paramref name="marca"/>.</summary>
    private static string BloqueDe(string texto, string marca)
    {
        var inicio = texto.IndexOf(marca, StringComparison.Ordinal);
        inicio.Should().BeGreaterThan(-1, $"control positivo: el bloque existe con esa forma ({marca})");

        var apertura = texto.IndexOf('{', inicio);
        var profundidad = 0;
        for (var i = apertura; i < texto.Length; i++)
        {
            if (texto[i] == '{') profundidad++;
            else if (texto[i] == '}' && --profundidad == 0) return texto[(apertura + 1)..i];
        }

        throw new InvalidOperationException($"El bloque de «{marca}» no tiene llaves balanceadas.");
    }

    /// <summary>Program.cs sin comentarios: una guarda comentada no se ejecuta y el ancla no puede darla por buena.</summary>
    private static string Program() => SinComentarios(Texto(Path.Combine(RaizDelRepositorio(), "src", "CaeManager.Web", "Program.cs")));

    private static string Seed() => Path.Combine(RaizDelRepositorio(), "src", "CaeManager.Infrastructure", "Persistence", "Seed");

    private static string Texto(string fichero) => File.ReadAllText(fichero);

    private static string Relativa(string fichero) => Path.GetRelativePath(RaizDelRepositorio(), fichero).Replace('\\', '/');

    private static IEnumerable<string> FicherosDeCodigo() =>
        Directory.EnumerateFiles(Path.Combine(RaizDelRepositorio(), "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") &&
                        !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"));

    private static string RaizDelRepositorio()
    {
        var actual = new DirectoryInfo(AppContext.BaseDirectory);

        while (actual is not null && !File.Exists(Path.Combine(actual.FullName, "CaeManager.slnx")))
            actual = actual.Parent;

        return actual?.FullName ?? throw new InvalidOperationException(
            "No se encontró CaeManager.slnx subiendo desde " + AppContext.BaseDirectory +
            " — este test necesita el árbol fuente del repositorio.");
    }
}
