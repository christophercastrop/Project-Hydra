using System.Text.RegularExpressions;
using FluentAssertions;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// Estos manejadores exponen <c>CalcularAsync</c> con el alcance como parámetro, y con <c>null</c>
/// devuelven el Tenant entero: solo sirve a un trabajo de fondo, sin usuario, ya acotado por
/// <c>AmbitoTenantExplicito</c>. Una sesión llega por MediatR a <c>Handle</c>, que aplica el alcance
/// del usuario. Instanciarlos a mano fuera de esos trabajos abriría esa vía a código interactivo.
/// </summary>
public class AlcanceDeTenantEnteroSoloEnTrabajosDeFondoTests
{
    private static readonly Regex InstanciacionManual = new(
        @"\bnew\s+Obtener(Visitas|SugerenciasVisitaCorreoPendientes|Alertas)QueryHandler\s*\(",
        RegexOptions.Compiled);

    private static readonly string[] TrabajosDeFondoAutorizados =
    [
        "src/CaeManager.Infrastructure/Alertas/EnvioAlertasVencimientoHostedService.cs",
        "src/CaeManager.Infrastructure/Visitas/VigilanciaVisitasUrgentesHostedService.cs",
    ];

    [Fact]
    public void Solo_los_trabajos_de_fondo_instancian_a_mano_estos_manejadores()
    {
        var raiz = RaizDelRepositorio();

        var quienesLosInstancian = Directory
            .EnumerateFiles(Path.Combine(raiz, "src"), "*.*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".cs", StringComparison.Ordinal) || f.EndsWith(".razor", StringComparison.Ordinal))
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                        && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(f => InstanciacionManual.IsMatch(File.ReadAllText(f)))
            .Select(f => Path.GetRelativePath(raiz, f).Replace('\\', '/'))
            .ToList();

        // Igualdad, no subconjunto: si uno deja de instanciarlos, esta lista se queda vieja y el
        // control positivo del instrumento se perdería.
        quienesLosInstancian.Should().BeEquivalentTo(TrabajosDeFondoAutorizados);
    }

    // IN-42: EmisorCaducidadesInbound lee el Tenant propietario entero (AlcanceTenantEnteroDeProceso, sin Asignación de Cartera)
    // porque lo llama un proceso de la plataforma sin actor. Es pública (Application no abre InternalsVisibleTo hacia
    // Infrastructure), así que esta guarda sustituye a la visibilidad: solo su declaración, su registro en DI y el servicio de
    // fondo pueden nombrarla en código. Una sesión que la inyectara, la resolviera o la instanciara aparecería aquí.
    private static readonly Regex MencionDelEmisor = new(@"\bEmisorCaducidadesInbound\b", RegexOptions.Compiled);

    private static readonly string[] QuienesPuedenNombrarAlEmisor =
    [
        "src/CaeManager.Application/Inbound/Caducidades/EmisorCaducidadesInbound.cs",
        "src/CaeManager.Infrastructure/DependencyInjection/InfrastructureServiceCollectionExtensions.cs",
        "src/CaeManager.Infrastructure/Inbound/Caducidades/CaducidadesInboundHostedService.cs",
    ];

    [Fact]
    public void Solo_el_servicio_de_fondo_de_caducidades_resuelve_o_instancia_el_emisor()
    {
        var raiz = RaizDelRepositorio();

        var quienesLoNombran = Directory
            .EnumerateFiles(Path.Combine(raiz, "src"), "*.*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".cs", StringComparison.Ordinal) || f.EndsWith(".razor", StringComparison.Ordinal))
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                        && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(f => NombraAlEmisor(File.ReadAllText(f)))
            .Select(f => Path.GetRelativePath(raiz, f).Replace('\\', '/'))
            .ToList();

        // Igualdad, no subconjunto: si uno deja de nombrarlo, la lista se queda vieja y el control positivo se perdería.
        quienesLoNombran.Should().BeEquivalentTo(QuienesPuedenNombrarAlEmisor);
    }

    [Theory]
    [InlineData("var e = new EmisorCaducidadesInbound(a, b);")]
    [InlineData("sp.GetRequiredService<EmisorCaducidadesInbound>();")]
    [InlineData("public Pagina(EmisorCaducidadesInbound emisor) { }")]
    [InlineData("services.AddScoped<CaeManager.Application.Inbound.Caducidades.EmisorCaducidadesInbound>();")]
    public void El_detector_ve_quien_nombra_al_emisor(string codigo) => NombraAlEmisor(codigo).Should().BeTrue();

    [Theory]
    [InlineData("/// <see cref=\"EmisorCaducidadesInbound\"/> en un comentario de documentación")]
    [InlineData("// EmisorCaducidadesInbound en un comentario")]
    [InlineData("class OtraCosa { }")]
    public void El_detector_no_cuenta_los_comentarios_ni_otros_nombres(string codigo) => NombraAlEmisor(codigo).Should().BeFalse();

    private static bool NombraAlEmisor(string texto) =>
        texto.Split('\n').Select(l => l.TrimStart()).Where(l => !l.StartsWith("//", StringComparison.Ordinal))
            .Any(l => MencionDelEmisor.IsMatch(l));

    private static string RaizDelRepositorio()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !dir.GetFiles("*.slnx").Any() && !dir.GetFiles("*.sln").Any())
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("No se encontró la raíz del repositorio.");
    }
}
