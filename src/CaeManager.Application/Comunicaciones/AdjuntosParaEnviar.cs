using CaeManager.Application.Integraciones;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;

namespace CaeManager.Application.Comunicaciones;

/// <summary>
/// La regla de los adjuntos de un correo saliente, antes de que salga: uno que TALVEG no pudiera registrar en el hilo no se
/// envía. Los límites son los de <see cref="AdjuntoMensaje"/>; aquí no se repite ninguno. Lo que devuelve es lo que se envía y
/// lo que se registra.
/// </summary>
internal static class AdjuntosParaEnviar
{
    public static readonly Error NoRegistrable = Error.Crear(
        "Conversacion.AdjuntoNoRegistrable",
        "El mensaje no ha salido: el nombre de uno de los adjuntos no se puede guardar. Acorta el nombre del archivo, vuelve a adjuntarlo y envíalo de nuevo.");

    /// <summary>
    /// El nombre no se corrige: si la ingesta tendría que cambiarlo para guardarlo, se rechaza. El tipo de contenido sí, con el
    /// criterio de los entrantes, porque el navegador lo deja vacío en muchos archivos legítimos.
    /// </summary>
    public static Result<IReadOnlyList<AdjuntoParaEnviarDto>?> Preparar(IReadOnlyList<AdjuntoParaEnviarDto>? adjuntos)
    {
        if (adjuntos is null)
            return Result.Exito(adjuntos);

        var preparados = new List<AdjuntoParaEnviarDto>(adjuntos.Count);
        foreach (var recibido in adjuntos)
        {
            var adjunto = recibido with { TipoContenido = AdjuntoMensaje.NormalizarTipoContenidoRecibido(recibido.TipoContenido) };

            // El constructor no mira el carácter nulo, que PostgreSQL no guarda: eso lo sabe la normalización de la ingesta.
            if (AdjuntoMensaje.NormalizarNombreArchivoRecibido(adjunto.NombreArchivo) != adjunto.NombreArchivo)
                return Result.Fallo<IReadOnlyList<AdjuntoParaEnviarDto>?>(NoRegistrable);

            try
            {
                AdjuntosDeEnvioAceptado.ExigirAdjuntable(adjunto);
            }
            catch (ArgumentException)
            {
                return Result.Fallo<IReadOnlyList<AdjuntoParaEnviarDto>?>(NoRegistrable);
            }

            preparados.Add(adjunto);
        }

        return Result.Exito<IReadOnlyList<AdjuntoParaEnviarDto>?>(preparados);
    }
}
