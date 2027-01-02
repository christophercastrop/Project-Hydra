namespace CaeManager.Application.Common;

/// <summary>
/// Kill switch de <see cref="Comunicaciones.Commands.DetectarActualizacionDocumentoDesdeAdjunto.DetectarActualizacionDocumentoDesdeAdjuntoCommand"/>
/// — decisión explícita del usuario, 2026-08-08. Envía el adjunto completo
/// de un mensaje de WhatsApp/correo (contenido externo, sin vetar por nadie
/// del equipo) a un proveedor de IA externo (Anthropic),
/// mismo riesgo que <see cref="DeteccionPreviaDocumentoOptions"/> pero
/// peor: aquello procesaba una subida manual ya iniciada por un usuario del
/// sistema; esto procesaría cualquier fichero que le llegue al buzón
/// conectado, sin que el remitente sea de confianza. Apagado por defecto
/// hasta que el DPA declare explícitamente este tratamiento — mientras
/// tanto, el flujo "Actualizar documentación desde conversación" existe
/// pero no hace ninguna llamada a IA, solo deja los campos en blanco para
/// que el gestor los rellene a mano.
///
/// <para>
/// Desde DN-K (D1 (a), 2026-11-22) la misma puerta cubre también la lectura en segundo plano de todos los adjuntos de
/// entrada (<see cref="Comunicaciones.LecturaVega.LecturaVegaAdjuntosEntrantesService"/>): con ella apagada ese paso no
/// enumera ningún Tenant ni llama a la IA. Encenderla activa F-05 a demanda, pero no la lectura de cada adjunto que
/// llegue: esa exige además su interruptor propio, <see cref="LecturaVegaAdjuntoOptions.Activa"/>, apagado por
/// defecto. Las dos quedan además detrás de Nivel 0 del Tenant.
/// </para>
/// </summary>
public class ExtraccionDocumentoAdjuntoOptions
{
    public const string SeccionConfiguracion = "ExtraccionDocumentoAdjunto";

    public bool Activa { get; set; }
}
