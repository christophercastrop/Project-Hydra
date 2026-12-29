using CaeManager.Application.Common;
using CaeManager.Application.Common.Archivos;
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
    public static async Task<Result<IReadOnlyList<AdjuntoParaEnviarDto>?>> PrepararAsync(
        IReadOnlyList<AdjuntoParaEnviarDto>? adjuntos, IFileStorageService almacen, CancellationToken cancellationToken)
    {
        var preparados = Preparar(adjuntos);
        if (preparados.EsFallido || preparados.Valor is null) return preparados;

        try
        {
            foreach (var adjunto in preparados.Valor)
            {
                using var flujo = new MemoryStream(adjunto.Contenido, writable: false);
                await almacen.ExigirAnalisisAsync(flujo, cancellationToken);
            }
            return preparados;
        }
        catch (AnalisisAntivirusException ex)
        {
            var codigo = ex.Resultado == ResultadoAntivirus.Deteccion
                ? "Conversacion.AdjuntoRechazado" : "Conversacion.AntivirusIndisponible";
            return Result.Fallo<IReadOnlyList<AdjuntoParaEnviarDto>?>(Error.Crear(codigo, ex.Message));
        }
    }

    /// <summary>El adjunto se señala por su posición: su nombre puede llevar datos personales.</summary>
    private static Error NoRegistrable(int posicion) => Error.Crear(
        "Conversacion.AdjuntoNoRegistrable",
        $"El mensaje no ha salido: el nombre del {posicion}.º adjunto no se puede guardar. Cambia el nombre del archivo por uno más corto, vuelve a adjuntarlo y envíalo de nuevo.");

    /// <summary>
    /// Un nombre que la ingesta tendría que cambiar para guardarlo se rechaza; el que pasa solo pierde los espacios de los
    /// extremos, como al registrarlo. El tipo de contenido se normaliza con el criterio de los entrantes, porque el navegador lo
    /// deja vacío en muchos archivos legítimos.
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
                return Result.Fallo<IReadOnlyList<AdjuntoParaEnviarDto>?>(NoRegistrable(preparados.Count + 1));

            try
            {
                AdjuntosDeEnvioAceptado.ExigirAdjuntable(adjunto);
            }
            catch (ArgumentException)
            {
                return Result.Fallo<IReadOnlyList<AdjuntoParaEnviarDto>?>(NoRegistrable(preparados.Count + 1));
            }

            // Después de comprobarlo: el constructor recorta el nombre, y lo enviado tiene que coincidir con lo registrado.
            preparados.Add(adjunto with { NombreArchivo = adjunto.NombreArchivo.Trim() });
        }

        return Result.Exito<IReadOnlyList<AdjuntoParaEnviarDto>?>(preparados);
    }
}
