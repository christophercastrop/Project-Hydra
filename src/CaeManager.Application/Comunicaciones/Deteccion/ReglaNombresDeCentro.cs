using CaeManager.Domain.Centros;

namespace CaeManager.Application.Comunicaciones.Deteccion;

/// <summary>
/// Freno determinista sobre el Centro que la IA propone a partir de un correo. Solo puede quitar la propuesta, nunca
/// poner otra: ante la duda, el Gestor CAE elige. La quita en tres casos, salvo que el correo nombre además al Centro
/// propuesto con un nombre que es solo suyo y que no se solapa con otro:
/// <list type="bullet">
/// <item>el correo usa un nombre que tienen dos o más Centros candidatos, o uno que forma parte del nombre de otro;</item>
/// <item>el correo usa un nombre que comparten otros dos o más Centros candidatos, aunque el propuesto no lo tenga;</item>
/// <item>el correo usa un nombre apuntado como «no confundir con» en el Centro propuesto, salvo que sea su nombre oficial.</item>
/// </list>
/// Un nombre con menos de <see cref="CentroAlias.MinimoLetrasONumeros"/> letras o números no cuenta, salvo el oficial de un
/// Centro («T4»), que solo sirve para quitar la propuesta cuando se solapa con otro nombre, nunca para mantenerla.
/// Compara palabras enteras, sin acentos, mayúsculas ni signos (<see cref="CentroAlias.Normalizar"/>).
/// </summary>
public static class ReglaNombresDeCentro
{
    public static Guid? Confirmar(Guid? propuesto, string textoCorreo, IReadOnlyList<CentroCandidatoVisitaDto> candidatos)
    {
        if (propuesto is null || candidatos.FirstOrDefault(c => c.Id == propuesto) is not { } centro)
            return null;

        var texto = Palabras(textoCorreo);
        var propios = NombresDe(centro).SelectMany(n => Apariciones(texto, n)).ToList();
        // Al Centro se le puede cambiar el nombre por uno que estaba apuntado como «no confundir»: manda el oficial.
        var oficial = CentroAlias.Normalizar(centro.Nombre);
        var parecidos = Normalizados(centro.NoConfundirCon).Where(n => n != oficial).SelectMany(n => Apariciones(texto, n)).ToList();
        var deOtros = candidatos.Where(c => c.Id != centro.Id).SelectMany(c => NombresDe(c).Append(CentroAlias.Normalizar(c.Nombre)).Where(n => n.Length > 0).Distinct()).GroupBy(n => n, StringComparer.Ordinal).ToList();
        var ajenos = deOtros.SelectMany(n => Apariciones(texto, n.Key)).Concat(parecidos).ToList();

        // Decide por su Centro la aparición de un nombre suyo que ningún nombre ajeno pisa. Si se pisan, solo manda el
        // suyo cuando contiene entero al ajeno: «Planta Norte II» no nombra a «Planta Norte». Si son iguales, si el ajeno
        // lo contiene o si solo comparten alguna palabra, no se sabe a cuál se refiere el correo.
        // De los suyos cuentan los más largos: «Planta» dentro de «Planta Norte» no es otra mención.
        if (propios.Where(p => !propios.Any(otra => otra.ContieneYEsMasLarga(p))).Any(p => ajenos.Where(p.Pisa).All(p.ContieneYEsMasLarga)))
            return propuesto;

        var compartidoPorOtros = deOtros.Any(n => n.Count() > 1 && CentroAlias.EsSuficiente(n.Key) && Apariciones(texto, n.Key).Any());
        var oficialCortoEnDisputa = !CentroAlias.EsSuficiente(oficial) && Apariciones(texto, oficial).Any(p => ajenos.Any(p.Pisa));
        return propios.Count > 0 || parecidos.Count > 0 || compartidoPorOtros || oficialCortoEnDisputa ? null : propuesto;
    }

    /// <summary>
    /// Si el texto que escribió la IA dice un nombre apuntado por el equipo que el correo no dice. Esos nombres son
    /// internos: una sugerencia sin Centro la lee quien ve el hilo, aunque no vea el Centro del que salió el nombre.
    /// No cuenta el que es además nombre oficial de un candidato. «PTR Norte» y «P.T.R. Norte» son el mismo; un nombre
    /// abreviado o dicho a medias no se reconoce.
    /// </summary>
    public static bool RevelaUnNombreApuntado(string textoIa, string textoCorreo, IReadOnlyList<CentroCandidatoVisitaDto> candidatos)
    {
        var escrito = Palabras(textoIa);
        var correo = Palabras(textoCorreo);
        var oficiales = candidatos.Select(c => CentroAlias.Normalizar(c.Nombre)).ToHashSet(StringComparer.Ordinal);
        return candidatos.SelectMany(c => Normalizados([.. c.OtrosNombres ?? [], .. c.NoConfundirCon ?? []]))
            .Where(n => !oficiales.Contains(n)).Select(n => n.Replace(" ", string.Empty))
            .Any(n => DiceJunto(escrito, n) && !DiceJunto(correo, n));
    }

    /// <summary>Si unas palabras seguidas, pegadas, dan el nombre entero.</summary>
    private static bool DiceJunto(string[] palabras, string nombreSinEspacios)
    {
        for (var i = 0; i < palabras.Length; i++)
        {
            var resto = nombreSinEspacios.AsSpan();
            for (var j = i; j < palabras.Length && resto.StartsWith(palabras[j], StringComparison.Ordinal); j++)
            {
                resto = resto[palabras[j].Length..];
                if (resto.IsEmpty)
                    return true;
            }
        }

        return false;
    }

    private static string[] Palabras(string texto) =>
        CentroAlias.Normalizar(texto).Split(' ', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>Palabras [<paramref name="Desde"/>, <paramref name="Hasta"/>) del correo en las que aparece un nombre.</summary>
    private readonly record struct Aparicion(int Desde, int Hasta)
    {
        public bool Pisa(Aparicion otra) => Desde < otra.Hasta && otra.Desde < Hasta;

        public bool ContieneYEsMasLarga(Aparicion otra) => Desde <= otra.Desde && otra.Hasta <= Hasta && this != otra;
    }

    private static IEnumerable<Aparicion> Apariciones(string[] texto, string nombre)
    {
        var palabras = nombre.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (palabras.Length == 0)
            yield break;
        for (var i = 0; i + palabras.Length <= texto.Length; i++)
            if (texto.AsSpan(i, palabras.Length).SequenceEqual(palabras))
                yield return new Aparicion(i, i + palabras.Length);
    }

    private static IEnumerable<string> NombresDe(CentroCandidatoVisitaDto centro) =>
        Normalizados([centro.Nombre, .. centro.OtrosNombres ?? []]);

    private static IEnumerable<string> Normalizados(IEnumerable<string>? nombres) =>
        (nombres ?? []).Select(CentroAlias.Normalizar).Where(CentroAlias.EsSuficiente).Distinct(StringComparer.Ordinal);
}
