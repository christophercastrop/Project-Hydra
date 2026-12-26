namespace CaeManager.Application.Common.Archivos;

/// <summary>Lo que lanza el almacén cuando no llega a abrir un archivo guardado.</summary>
public static class AperturaDeArchivo
{
    /// <summary>
    /// No hay archivo, no hay carpeta o no hay permiso. Solo lo primero dice algo del archivo; los otros dos son del almacén y
    /// pueden ser pasajeros. Quien responde a una persona y no guarda nada los trata igual; quien cierra algo sin vuelta atrás
    /// solo puede hacerlo con <see cref="FileNotFoundException"/>.
    /// </summary>
    public static bool NoLlegoAAbrirse(Exception error) =>
        error is FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException;
}
