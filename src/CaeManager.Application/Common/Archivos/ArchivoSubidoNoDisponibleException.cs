using CaeManager.Domain.Common;

namespace CaeManager.Application.Common.Archivos;

/// <summary>
/// No se guardó nada porque una fila iba a quedar apuntando a un archivo subido que no está en el almacén, o que no se ha
/// podido comprobar. <c>ConcurrenciaBehavior</c> la convierte en el fallo del comando, con <see cref="Error"/> como texto.
/// </summary>
public sealed class ArchivoSubidoNoDisponibleException : Exception
{
    public const string CodigoAusente = "ArchivoSubido.YaNoEsta";
    public const string CodigoSinComprobar = "ArchivoSubido.SinComprobar";

    private ArchivoSubidoNoDisponibleException(Error error) : base(error.Mensaje) => Error = error;

    public Error Error { get; }

    /// <summary>Se comprobó y no está: hay que volver a subirlo.</summary>
    public static ArchivoSubidoNoDisponibleException Ausente() => new(Error.Crear(
        CodigoAusente, "El archivo que subiste ya no está disponible. Vuelve a adjuntarlo y guarda de nuevo."));

    /// <summary>No se pudo comprobar, que no es lo mismo que no estar: el archivo se conserva y basta con repetir.</summary>
    public static ArchivoSubidoNoDisponibleException SinComprobar() => new(Error.Crear(
        CodigoSinComprobar, "Ahora mismo no podemos comprobar el archivo que subiste, así que no hemos guardado nada. Inténtalo de nuevo en unos minutos."));
}
