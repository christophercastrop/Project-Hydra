using CaeManager.Domain.Centros;

namespace CaeManager.Application.Comunicaciones.Deteccion;

/// <summary>
/// Freno determinista sobre el Centro que la IA propone a partir de un correo. Solo puede quitar la propuesta, nunca
/// poner otra: ante la duda, el Gestor CAE elige. La quita en dos casos, salvo que el correo nombre además al Centro
/// propuesto con un nombre que es solo suyo:
/// <list type="bullet">
/// <item>el correo usa un nombre que tienen dos o más Centros candidatos;</item>
/// <item>el correo usa un nombre apuntado como «no confundir con» en el Centro propuesto.</item>
/// </list>
/// Compara palabras enteras, sin acentos, mayúsculas ni signos (<see cref="CentroAlias.Normalizar"/>).
/// </summary>
public static class ReglaNombresDeCentro
{
    public static Guid? Confirmar(Guid? propuesto, string textoCorreo, IReadOnlyList<CentroCandidatoVisitaDto> candidatos)
    {
        if (propuesto is null || candidatos.FirstOrDefault(c => c.Id == propuesto) is not { } centro)
            return null;

        var texto = $" {CentroAlias.Normalizar(textoCorreo)} ";

        // Manda el nombre más largo: «Planta Norte II» contiene «Planta Norte», y quien escribe el largo no está nombrando el
        // corto. Vale en los dos sentidos, porque el largo puede ser el del Centro propuesto o el del parecido.
        var propios = NombresDe(centro).ToList();
        var parecidos = Normalizados(centro.NoConfundirCon).ToList();
        bool Usa(string nombre, IEnumerable<string> masLargos) =>
            masLargos.OrderByDescending(l => l.Length).Aggregate(texto, Quitar).Contains($" {nombre} ", StringComparison.Ordinal);

        var usaUnParecido = parecidos.Any(p => Usa(p, propios.Where(n => n.Length > p.Length)));
        var nombresDeOtros = candidatos.Where(c => c.Id != centro.Id).SelectMany(NombresDe).ToHashSet(StringComparer.Ordinal);
        var usados = propios.Where(n => Usa(n, parecidos.Where(p => p.Length >= n.Length))).ToList();

        if (usados.Any(n => !nombresDeOtros.Contains(n)))
            return propuesto;

        return usaUnParecido || usados.Count > 0 ? null : propuesto;
    }

    private static IEnumerable<string> NombresDe(CentroCandidatoVisitaDto centro) =>
        Normalizados([centro.Nombre, .. centro.OtrosNombres ?? []]);

    private static IEnumerable<string> Normalizados(IEnumerable<string>? nombres) =>
        (nombres ?? []).Select(CentroAlias.Normalizar).Where(n => n.Length > 0).Distinct(StringComparer.Ordinal);

    /// <summary>Repite hasta que no queda: dos apariciones seguidas comparten el espacio que las separa.</summary>
    private static string Quitar(string texto, string nombre)
    {
        var buscado = $" {nombre} ";
        while (texto.Contains(buscado, StringComparison.Ordinal))
            texto = texto.Replace(buscado, " | ", StringComparison.Ordinal);
        return texto;
    }
}
