namespace CaeManager.Application.Common;

/// <summary>
/// Los códigos de <see cref="IEmailService"/> que demuestran que el correo no salió: guarda cerrada, SMTP sin configurar, orden o
/// credenciales rechazadas y fallo antes de empezar a transmitir. Con cualquier otro (<c>Email.ErrorRed</c>, por ejemplo) el
/// servidor pudo aceptar el mensaje, y repetir el envío podría duplicarlo.
/// </summary>
public static class FalloCorreoSinEnvio
{
    /// <summary>Falló la conexión, el TLS o la autenticación, o venció el tope, antes de entregar el mensaje al servidor.</summary>
    public const string SinConexion = "Email.SinConexion";

    public static bool Acreditado(string codigo) =>
        codigo is "Email.EnvioCerrado" or "Email.NoConfigurado" or "Email.ErrorApi" or SinConexion;
}
