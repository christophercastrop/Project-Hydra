namespace CaeManager.Domain.Comunicaciones;

/// <summary>
/// Un texto que llega de fuera, con lo que PostgreSQL no admite (el carácter nulo y la mitad suelta de un par sustituto, que
/// deja un recorte) cambiado por el carácter de reemplazo. Uno por uno: ni la longitud ni las posiciones cambian.
/// </summary>
internal static class TextoGuardable
{
    private const char Reemplazo = '\uFFFD';

    public static string De(string texto)
    {
        char[]? corregido = null;
        for (var i = 0; i < texto.Length; i++)
        {
            if (i + 1 < texto.Length && char.IsSurrogatePair(texto[i], texto[i + 1]))
                i++;
            else if (texto[i] == '\0' || char.IsSurrogate(texto[i]))
                (corregido ??= texto.ToCharArray())[i] = Reemplazo;
        }

        return corregido is null ? texto : new string(corregido);
    }
}
