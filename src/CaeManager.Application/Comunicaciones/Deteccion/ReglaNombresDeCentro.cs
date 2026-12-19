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

        // Se quitan primero los parecidos: «Planta Norte II» contiene «Planta Norte», y sin quitarlo parecería que el
        // correo nombra al Centro propuesto.
        var sinParecidos = texto;
        foreach (var parecido in Normalizados(centro.NoConfundirCon).OrderByDescending(p => p.Length))
            sinParecidos = Quitar(sinParecidos, parecido);
        var usaUnParecido = !string.Equals(sinParecidos, texto, StringComparison.Ordinal);

        var nombresDeOtros = candidatos.Where(c => c.Id != centro.Id).SelectMany(NombresDe).ToHashSet(StringComparer.Ordinal);
        var usados = NombresDe(centro).Where(n => sinParecidos.Contains($" {n} ", StringComparison.Ordinal)).ToList();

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
