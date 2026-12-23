namespace CaeManager.Domain.Common;

/// <summary>
/// Extensión con la que el almacén guarda un archivo a partir del nombre recibido. Vive aquí porque tienen que coincidir
/// en ella quien escribe el fichero y quien acorta un nombre antes de guardarlo: si cada uno la calculase a su manera, el
/// nombre acortado podría acabar con una extensión que el original no tenía.
/// </summary>
public static class NombreArchivoDefinitivo
{
    /// <summary>
    /// Con el punto. Lo que pasa de aquí tras el último punto es texto, no la extensión de un fichero: el archivo se guarda
    /// sin ninguna, porque una muy larga supera lo que el sistema de ficheros admite en un nombre y perdería el archivo.
    /// </summary>
    public const int LongitudMaximaExtension = 20;

    /// <summary>El nombre sin los sufijos <c>.tmp-…</c> del final, reservados a las escrituras temporales del almacén.</summary>
    public static string SinSufijosTemporales(string nombre)
    {
        var extension = Path.GetExtension(nombre);
        while (extension.StartsWith(".tmp-", StringComparison.OrdinalIgnoreCase))
        {
            nombre = nombre[..^extension.Length];
            extension = Path.GetExtension(nombre);
        }

        return nombre;
    }

    /// <summary>En minúsculas y con el punto; vacía si no tiene o si pasa de <see cref="LongitudMaximaExtension"/>.</summary>
    public static string Extension(string nombre)
    {
        var extension = ExtensionCompleta(nombre);
        return extension.Length > LongitudMaximaExtension ? string.Empty : extension;
    }

    /// <summary>La que declara el nombre, en minúsculas y con el punto, aunque sea tan larga que el almacén no la guarde.</summary>
    public static string ExtensionCompleta(string nombre) => Path.GetExtension(SinSufijosTemporales(nombre)).ToLowerInvariant();
}
