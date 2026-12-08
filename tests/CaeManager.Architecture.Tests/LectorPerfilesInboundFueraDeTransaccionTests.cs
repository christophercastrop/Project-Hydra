using System.Text.RegularExpressions;
using FluentAssertions;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// IN-43b, PR 2a: <c>app_inbound_perfiles_del_contrato</c> deja su traza (DN-c) en la sentencia que da la lectura, y el SQL no
/// puede impedir que el rollback de una transacción del llamante la borre. Por eso <c>cae_app_runtime</c> solo la ejecuta
/// desde la migración <c>ConcedeLecturaPerfilesDelContratoAlRuntime</c>, en la misma PR que su único llamante,
/// <c>LectorPerfilesInboundEnBase</c>, que rechaza antes de llamar toda transacción de EF o ambiental. Este trinquete lee el
/// texto: que la guarda va antes de la llamada en el mismo método, que mira las dos transacciones y que ningún otro fichero
/// de <c>src</c> fuera de las migraciones nombra la función. El rechazo real lo prueba <c>LecturaInboundBajoRuntimeTests</c>
/// en CI.
/// </summary>
public class LectorPerfilesInboundFueraDeTransaccionTests
{
    private const string Funcion = "app_inbound_perfiles_del_contrato";
    private const string Lector = "src/CaeManager.Infrastructure/Inbound/Autorizacion/LectorPerfilesInboundEnBase.cs";
    private const string LlamadaALaGuarda = "ExigirFueraDeTransaccion();";

    private static readonly Regex Comentario = new(@"//.*$", RegexOptions.Multiline);

    [Fact]
    public void El_lector_exige_estar_fuera_de_transaccion_antes_de_llamar_a_la_funcion()
    {
        var codigo = SinComentarios(File.ReadAllText(Ruta(Lector)));

        Fallos(codigo).Should().BeEmpty("la traza de la lectura no puede depender del commit de quien llama (DN-c)");
    }

    [Fact]
    public void Control_el_trinquete_ve_una_llamada_sin_guarda_o_una_guarda_que_solo_mira_una_transaccion()
    {
        // Mata la ceguera: si la comprobación no viera estas tres mutaciones del lector real, el test de arriba pasaría por ella.
        var codigo = SinComentarios(File.ReadAllText(Ruta(Lector)));
        codigo.Should().Contain(LlamadaALaGuarda + "\n", "control: el lector llama a la guarda en su propia línea");

        Fallos(codigo.Replace("        " + LlamadaALaGuarda + "\n", string.Empty, StringComparison.Ordinal))
            .Should().NotBeEmpty("sin la llamada a la guarda");
        Fallos(codigo.Replace(" || System.Transactions.Transaction.Current is not null", string.Empty, StringComparison.Ordinal))
            .Should().NotBeEmpty("con una guarda que no mira la transacción ambiental");
        Fallos(codigo.Replace("dbContext.Database.CurrentTransaction is not null || ", string.Empty, StringComparison.Ordinal))
            .Should().NotBeEmpty("con una guarda que no mira la transacción de EF");
    }

    [Fact]
    public void Solo_el_lector_nombra_la_funcion_fuera_de_las_migraciones()
    {
        var raiz = RaizDelRepositorio();
        var src = Path.Combine(raiz, "src");
        var migraciones = Path.Combine(src, "CaeManager.Migrations.PostgreSQL") + Path.DirectorySeparatorChar;

        var quienes = Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.StartsWith(migraciones, StringComparison.Ordinal))
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(f => SinComentarios(File.ReadAllText(f)).Contains(Funcion, StringComparison.Ordinal))
            .Select(f => Path.GetRelativePath(raiz, f).Replace('\\', '/'))
            .ToList();

        quienes.Should().Equal([Lector], "otro llamante podría ejecutar la función dentro de una transacción y deshacer la traza");
    }

    private static List<string> Fallos(string codigo)
    {
        var fallos = new List<string>();
        var llamadas = Regex.Matches(codigo, Regex.Escape(Funcion)).Select(m => m.Index).ToList();
        if (llamadas.Count == 0)
            fallos.Add("el lector no nombra la función");

        foreach (var llamada in llamadas)
        {
            var metodo = codigo.LastIndexOf("public async Task", llamada, StringComparison.Ordinal);
            var guarda = metodo < 0 ? -1 : codigo.IndexOf(LlamadaALaGuarda, metodo, StringComparison.Ordinal);
            if (metodo < 0 || guarda < 0 || guarda > llamada)
                fallos.Add($"la llamada de la posición {llamada} no va precedida de {LlamadaALaGuarda} en su método");
        }

        var declaracion = codigo.IndexOf("private void ExigirFueraDeTransaccion()", StringComparison.Ordinal);
        if (declaracion < 0)
        {
            fallos.Add("falta la guarda");
            return fallos;
        }

        var cuerpo = Regex.Replace(codigo[declaracion..codigo.IndexOf("}", declaracion, StringComparison.Ordinal)], @"\s+", " ");
        if (!cuerpo.Contains("if (dbContext.Database.CurrentTransaction is not null || System.Transactions.Transaction.Current is not null) throw new InvalidOperationException(", StringComparison.Ordinal))
            fallos.Add("la guarda no rechaza a la vez la transacción de EF y la ambiental");
        return fallos;
    }

    private static string SinComentarios(string codigo) => Comentario.Replace(codigo.ReplaceLineEndings("\n"), string.Empty);

    private static string Ruta(string relativa) => Path.Combine(RaizDelRepositorio(), relativa.Replace('/', Path.DirectorySeparatorChar));

    private static string RaizDelRepositorio()
    {
        var actual = new DirectoryInfo(AppContext.BaseDirectory);

        while (actual is not null && !File.Exists(Path.Combine(actual.FullName, "CaeManager.slnx")))
            actual = actual.Parent;

        actual.Should().NotBeNull("los tests tienen que correr dentro del repositorio");
        return actual!.FullName;
    }
}
