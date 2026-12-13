namespace CaeManager.Application.Common;

/// <summary>
/// Clasifica un correo para decidir qué pie institucional lleva (sistema de
/// correo TALVEG): el motivo por el que se recibe y cómo dejar de recibirlo,
/// obligatorio en los informativos y recomendable en el resto. No decide nada
/// de contenido — el <c>cuerpoHtml</c> lo sigue componiendo cada llamador; el
/// envoltorio de marca solo elige la plantilla de pie según este valor.
/// </summary>
public enum TipoAvisoCorreo
{
    /// <summary>Acción puntual que la propia persona disparó (alta, credenciales). Pie mínimo, sin explicar el motivo.</summary>
    Transaccional,

    /// <summary>Relacionado con el acceso a la cuenta (restablecer contraseña, acceso de soporte). Pie fijo: se envía siempre y no se puede desactivar.</summary>
    Seguridad,

    /// <summary>Resumen o notificación periódica (alertas, informes). Pie con el motivo de por qué llega. No hay hoy una preferencia por destinatario para desactivarlo.</summary>
    Informativo,

    /// <summary>
    /// Reclamación de documentación a una Empresa contraparte o Cliente: la
    /// persona destinataria no lo disparó, y el correo espera una respuesta
    /// suya, no que lo ignore. Pie que dice que llega a través de TALVEG en
    /// nombre de quien reclama.
    ///
    /// <para>
    /// Invita a responder <b>solo cuando el envío lleva <c>Reply-To</c></b>
    /// (decisión D3, 2026-09-19: la respuesta la recibe el Gestor CAE que
    /// emite la reclamación). Sin él, calla — el correo sale del buzón de
    /// TALVEG y una respuesta moriría ahí, que es lo que #698 corrigió
    /// quitando la frase. Las dos mitades de la regla viven en
    /// <c>SmtpEmailService.EnvolverEnPlantillaDeMarca</c>, cada una con su
    /// test.
    /// </para>
    /// </summary>
    Requerimiento,

    /// <summary>El propio cuerpo localizado explica el motivo de la invitación y cuándo ignorarla.</summary>
    InvitacionAltaTec,
}
