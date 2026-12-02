using System.Text.RegularExpressions;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// Lectura por líneas de los workflows de <c>.github/workflows</c>, sin parser de
/// YAML: los workflows del repositorio usan sangría de dos espacios, con los jobs
/// a dos espacios y sus claves a cuatro. Lo usan los tests que fijan reglas sobre
/// los jobs (runner propio, servicio de PostgreSQL).
/// </summary>
internal static class WorkflowsDeCi
{
    private static readonly Regex InicioDeJob = new(@"^  [""']?[A-Za-z0-9_-]+[""']?:\s*(#.*)?$", RegexOptions.Compiled);

    private static readonly Regex InicioDeJobs = new(@"^jobs:\s*(#.*)?$", RegexOptions.Compiled);

    internal static bool EsInicioDeJobs(string linea) => InicioDeJobs.IsMatch(linea);

    internal sealed record Job(string Nombre, List<string> Lineas);

    internal static IEnumerable<string> Rutas() =>
        Directory.EnumerateFiles(Path.Combine(RaizDelRepositorio(), ".github", "workflows"), "*.y*ml");

    internal static bool EsComentario(string linea) => linea.TrimStart().StartsWith('#');

    internal static int Sangria(string linea) => linea.Length - linea.TrimStart().Length;

    /// <summary>Jobs del bloque <c>jobs:</c>, cada uno con sus líneas (sin la del nombre).</summary>
    internal static IEnumerable<Job> JobsDe(IReadOnlyList<string> lineas)
    {
        var enJobs = false;
        string? actual = null;
        var bloque = new List<string>();

        foreach (var linea in lineas)
        {
            if (!enJobs)
            {
                enJobs = EsInicioDeJobs(linea);
                continue;
            }

            if (linea.Length > 0 && !char.IsWhiteSpace(linea[0]) && !linea.StartsWith('#'))
                break;

            if (InicioDeJob.IsMatch(linea))
            {
                if (actual is not null)
                    yield return new Job(actual, bloque);
                actual = linea.Split('#')[0].Trim().TrimEnd(':').Trim('"', '\'');
                bloque = [];
                continue;
            }

            if (actual is not null)
                bloque.Add(linea);
        }

        if (actual is not null)
            yield return new Job(actual, bloque);
    }

    /// <summary>
    /// Líneas del bloque que abre la clave <paramref name="clave"/> a la sangría
    /// <paramref name="sangria"/>, incluida la propia línea de la clave; vacío si no está.
    /// </summary>
    internal static List<string> Bloque(IReadOnlyList<string> lineas, string clave, int sangria)
    {
        var prefijo = new string(' ', sangria) + clave + ":";
        var inicio = -1;
        for (var i = 0; i < lineas.Count; i++)
        {
            if (lineas[i].StartsWith(prefijo, StringComparison.Ordinal) && Sangria(lineas[i]) == sangria)
            {
                inicio = i;
                break;
            }
        }

        if (inicio < 0)
            return [];

        var bloque = new List<string> { lineas[inicio] };
        for (var i = inicio + 1; i < lineas.Count; i++)
        {
            var linea = lineas[i];
            if (linea.Trim().Length > 0 && !EsComentario(linea) && Sangria(linea) <= sangria)
                break;
            bloque.Add(linea);
        }

        return bloque;
    }

    internal static string RaizDelRepositorio()
    {
        var actual = new DirectoryInfo(AppContext.BaseDirectory);

        while (actual is not null && !File.Exists(Path.Combine(actual.FullName, "CaeManager.slnx")))
            actual = actual.Parent;

        if (actual is null)
            throw new InvalidOperationException(
                "No se encontró CaeManager.slnx subiendo desde " + AppContext.BaseDirectory +
                " — este test necesita el árbol fuente del repositorio, no solo los ensamblados compilados.");

        return actual.FullName;
    }
}
