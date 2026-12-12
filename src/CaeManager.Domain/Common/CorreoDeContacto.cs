namespace CaeManager.Domain.Common;

/// <summary>
/// Regla única de formato de un correo de persona de contacto, compartida por las entidades que guardan uno y por sus
/// validadores y handlers: una sola arroba, ni al principio ni al final (lo mismo que comprueba <c>EmailAddress()</c> de
/// FluentValidation) y sin espacios en ningún sitio. Se aplica al valor ya recortado; la longitud máxima la pone cada
/// columna y se comprueba aparte, también sobre el valor recortado.
/// </summary>
/// <remarks>
/// Es la regla de <c>Visita.EsCorreoDeContactoValido</c> (que la usa, con su longitud) extraída para que el contacto de la
/// Empresa contratista del contrato de acceso (B-06) valide lo mismo en el validador, el handler y el dominio.
/// </remarks>
public static class CorreoDeContacto
{
    /// <summary>
    /// <c>true</c> si <paramref name="texto"/> tiene una sola arroba, que no es ni el primer ni el último carácter, y ningún
    /// espacio en blanco. No recorta: quien llama pasa el valor recortado.
    /// </summary>
    public static bool TieneFormatoValido(string texto)
    {
        ArgumentNullException.ThrowIfNull(texto);
        var arroba = texto.IndexOf('@');
        return arroba > 0 && arroba == texto.LastIndexOf('@') && arroba < texto.Length - 1
            && !texto.Any(char.IsWhiteSpace);
    }
}
