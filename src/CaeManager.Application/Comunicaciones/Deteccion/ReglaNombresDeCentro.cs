using CaeManager.Domain.Centros;

namespace CaeManager.Application.Comunicaciones.Deteccion;

/// <summary>
/// Freno determinista sobre el Centro que la IA propone a partir de un correo. Solo puede quitar la propuesta, nunca
/// poner otra: ante la duda, el Gestor CAE elige. La quita en dos casos, salvo que el correo nombre además al Centro
/// propuesto con un nombre que es solo suyo y que no se solapa con otro:
/// <list type="bullet">
/// <item>el correo usa un nombre que tienen dos o más Centros candidatos, o uno que forma parte del nombre de otro;</item>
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

        var texto = CentroAlias.Normalizar(textoCorreo).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var propios = NombresDe(centro).SelectMany(n => Apariciones(texto, n)).ToList();
        var parecidos = Normalizados(centro.NoConfundirCon).SelectMany(n => Apariciones(texto, n)).ToList();
        var ajenos = candidatos.Where(c => c.Id != centro.Id).SelectMany(NombresDe).Distinct(StringComparer.Ordinal)
            .SelectMany(n => Apariciones(texto, n)).Concat(parecidos).ToList();

        // Decide por su Centro la aparición de un nombre suyo que ningún nombre ajeno pisa. Si se pisan, solo manda el
        // suyo cuando contiene entero al ajeno: «Planta Norte II» no nombra a «Planta Norte». Si son iguales, si el ajeno
        // lo contiene o si solo comparten alguna palabra, no se sabe a cuál se refiere el correo.
        // De los suyos cuentan los más largos: «Planta» dentro de «Planta Norte» no es otra mención.
        if (propios.Where(p => !propios.Any(otra => otra.ContieneYEsMasLarga(p))).Any(p => ajenos.Where(p.Pisa).All(p.ContieneYEsMasLarga)))
            return propuesto;

        return propios.Count > 0 || parecidos.Count > 0 ? null : propuesto;
    }

    /// <summary>Palabras [<paramref name="Desde"/>, <paramref name="Hasta"/>) del correo en las que aparece un nombre.</summary>
    private readonly record struct Aparicion(int Desde, int Hasta)
    {
        public bool Pisa(Aparicion otra) => Desde < otra.Hasta && otra.Desde < Hasta;

        public bool ContieneYEsMasLarga(Aparicion otra) => Desde <= otra.Desde && otra.Hasta <= Hasta && this != otra;
    }

    private static IEnumerable<Aparicion> Apariciones(string[] texto, string nombre)
    {
        var palabras = nombre.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i + palabras.Length <= texto.Length; i++)
            if (texto.AsSpan(i, palabras.Length).SequenceEqual(palabras))
                yield return new Aparicion(i, i + palabras.Length);
    }

    private static IEnumerable<string> NombresDe(CentroCandidatoVisitaDto centro) =>
        Normalizados([centro.Nombre, .. centro.OtrosNombres ?? []]);

    private static IEnumerable<string> Normalizados(IEnumerable<string>? nombres) =>
        (nombres ?? []).Select(CentroAlias.Normalizar).Where(n => n.Length > 0).Distinct(StringComparer.Ordinal);
}
