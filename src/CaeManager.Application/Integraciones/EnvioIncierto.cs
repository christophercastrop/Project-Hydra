using CaeManager.Domain.Common;

namespace CaeManager.Application.Integraciones;

/// <summary>
/// El proveedor pudo aceptar el envío, pero no lo confirmó: tiempo agotado, conexión cortada, 408 o 5xx en la llamada
/// que entrega el mensaje. Repetirlo puede duplicarlo, así que quien lo recibe no lo reintenta ni afirma que no salió.
/// Un rechazo (4xx) o un fallo al conectar no son inciertos: constan como no enviados.
/// </summary>
public static class EnvioIncierto
{
    public const string Codigo = "Envio.ResultadoIncierto";

    public static Error Correo { get; } = Error.Crear(
        Codigo, "No sabemos si el correo salió. Compruébalo en Enviados de Outlook antes de repetirlo.");

    public static Error WhatsApp { get; } = Error.Crear(
        Codigo, "No sabemos si el mensaje de WhatsApp salió. Confírmalo con el destinatario antes de repetirlo.");

    public static bool Es(Error error) => error.Codigo == Codigo;
}
