using CaeManager.Application.Common;
using CaeManager.Application.Common.Archivos;
using CaeManager.Application.Integraciones;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using Microsoft.Extensions.Logging;

namespace CaeManager.Application.Comunicaciones;

/// <summary>
/// Los archivos de un mensaje que el proveedor ya ha aceptado y que registra <see cref="RegistroEnvioAceptado"/>. Se almacenan
/// una sola vez y cada intento de registro los vuelve a adjuntar. El que falla se traza por su posición, porque su nombre puede
/// llevar datos personales, y no impide que consten el mensaje ni los demás. Nada de aquí lanza.
/// </summary>
/// <param name="conversacionId">La conversación de la que salió, para las trazas; null en un mensaje nuevo.</param>
internal sealed class AdjuntosDeEnvioAceptado(
    RegistroEnvioAceptado registro, EnvioAceptado aceptado, Guid? conversacionId, IFileStorageService almacenamiento,
    GuardadoConApunte guardado, ILogger logger)
{
    /// <summary>Para almacenar todos los adjuntos de un mensaje ya enviado: un almacén que no responde no puede impedir registrarlo.</summary>
    private static readonly TimeSpan TopeDelAlmacen = TimeSpan.FromSeconds(15);

    private readonly List<(AdjuntoParaEnviarDto Adjunto, string ArchivoUrl)> _almacenados = [];

    public static async Task<string> AlmacenarAsync(
        GuardadoConApunte guardado, AdjuntoParaEnviarDto adjunto, CancellationToken cancellationToken)
    {
        using var flujo = new MemoryStream(adjunto.Contenido);
        return await guardado.GuardarAsync(flujo, adjunto.NombreArchivo, cancellationToken);
    }

    public static void Adjuntar(Mensaje mensaje, AdjuntoParaEnviarDto adjunto, string archivoUrl) =>
        mensaje.AgregarAdjunto(adjunto.NombreArchivo, adjunto.TipoContenido, adjunto.Contenido.LongLength, archivoUrl);

    /// <summary>
    /// Lanza si el adjunto no se podría asociar a un mensaje, por sus metadatos o por la referencia que dio el almacén. Las
    /// reglas son las de <see cref="AdjuntoMensaje"/>; antes de almacenarlo no hay referencia que comprobar.
    /// </summary>
    public static void ExigirAdjuntable(AdjuntoParaEnviarDto adjunto, string archivoUrl = "sin-almacenar") =>
        _ = new AdjuntoMensaje(IdentificadorEntidad.Nuevo(), adjunto.NombreArchivo, adjunto.TipoContenido, adjunto.Contenido.LongLength, archivoUrl);

    public async Task AlmacenarAsync(IReadOnlyList<AdjuntoParaEnviarDto>? adjuntos)
    {
        var recibidos = adjuntos ?? [];
        using var tope = new CancellationTokenSource(TopeDelAlmacen);
        for (var i = 0; i < recibidos.Count; i++)
        {
            try
            {
                // El almacén guarda en el Tenant del circuito: con otra identidad podría no ser el de la conversación.
                if (!await registro.SigueLaIdentidadAsync(aceptado))
                {
                    logger.LogError(
                        "El mensaje {MensajeExternoId} se envió por Graph pero {Adjuntos} de sus adjuntos no se almacenaron para la conversación {ConversacionId}: el circuito ya no tiene la identidad que autorizó el envío. Requiere reconciliación manual.",
                        aceptado.MensajeExternoId, recibidos.Count - i, conversacionId);
                    break;
                }

                ExigirAdjuntable(recibidos[i]);
                var archivoUrl = await AlmacenarAsync(guardado, recibidos[i], tope.Token);
                try
                {
                    ExigirAdjuntable(recibidos[i], archivoUrl);
                }
                catch (ArgumentException)
                {
                    // Sin referencia no hay con qué borrarlo.
                    if (!string.IsNullOrWhiteSpace(archivoUrl))
                        await EliminarSinReferenciaAsync([archivoUrl]);
                    throw;
                }

                _almacenados.Add((recibidos[i], archivoUrl));
            }
#pragma warning disable CA1031 // El mensaje ya salió: que falle un adjunto no puede dejarlo sin registrar.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                logger.LogError(
                    "El mensaje {MensajeExternoId} se envió por Graph pero su adjunto número {Posicion} no se pudo guardar en la conversación {ConversacionId}. Requiere reconciliación manual. {Diagnostico}",
                    aceptado.MensajeExternoId, i + 1, conversacionId, DiagnosticoExcepcion.Describir(ex));
            }
        }
    }

    public void AdjuntarA(Mensaje mensaje)
    {
        foreach (var (adjunto, archivoUrl) in _almacenados)
            Adjuntar(mensaje, adjunto, archivoUrl);
    }

    /// <summary>Solo se borran si se confirma que ningún mensaje los referencia; ante la duda se conservan y se traza cuántos son.</summary>
    public async Task TrasRegistrarAsync(ResultadoRegistro resultado)
    {
        if (_almacenados.Count == 0 || resultado == ResultadoRegistro.Consta)
            return;
        if (resultado == ResultadoRegistro.NoConsta)
            await EliminarSinReferenciaAsync([.. _almacenados.Select(a => a.ArchivoUrl)]);
        else
            logger.LogError(
                "No se sabe si el mensaje {MensajeExternoId} enviado por Graph consta en la conversación {ConversacionId}: se conservan sus {Archivos} archivos almacenados, que pueden no tener referencia. Requiere reconciliación manual.",
                aceptado.MensajeExternoId, conversacionId, _almacenados.Count);
    }

    /// <summary>
    /// Solo con la falta de referencia confirmada. El borrado no afecta al resultado del envío: lo que no se pueda borrar queda
    /// en la traza, con cuántos son y sin sus nombres (mismo criterio que la ingesta de correo con sus archivos huérfanos).
    /// El almacén busca el archivo en el Tenant del circuito y no avisa si no lo encuentra, así que un borrado solo cuenta como
    /// hecho si el circuito seguía con la identidad del envío antes y después.
    /// </summary>
    private async Task EliminarSinReferenciaAsync(IReadOnlyList<string> archivos)
    {
        using var tope = new CancellationTokenSource(TopeDelAlmacen);
        var sinBorrar = 0;
        Exception? fallo = null;
        foreach (var archivoUrl in archivos)
        {
            try
            {
                if (await registro.SigueLaIdentidadAsync(aceptado))
                {
                    await almacenamiento.EliminarAsync(archivoUrl, tope.Token);
                    if (await registro.SigueLaIdentidadAsync(aceptado))
                        continue;
                }

                sinBorrar++;
            }
#pragma warning disable CA1031 // El mensaje ya salió: limpiar un archivo no puede devolver un error que invite a repetirlo.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                sinBorrar++;
                fallo = ex;
            }
        }

        if (sinBorrar > 0)
            logger.LogError(
                "No se pudo confirmar el borrado de {Archivos} archivos sin referencia del mensaje {MensajeExternoId} enviado por Graph en la conversación {ConversacionId}. Requiere reconciliación manual. {Diagnostico}",
                sinBorrar, aceptado.MensajeExternoId, conversacionId, fallo is null ? null : DiagnosticoExcepcion.Describir(fallo));
    }
}
