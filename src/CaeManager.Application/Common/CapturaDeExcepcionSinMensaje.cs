namespace CaeManager.Application.Common;

/// <summary>
/// Marca compartida por el adaptador de alertas y el filtro de privacidad de Sentry.
/// La clave identifica el evento que debe sanearse. El indicador se limita al flujo de ejecución
/// de la captura para silenciar el diagnóstico del SDK, que puede escribir el mensaje antes del filtro.
/// </summary>
public static class CapturaDeExcepcionSinMensaje
{
    public const string ClaveCapturaSinMensaje = "caemanager.captura_sin_mensaje";
    private static readonly AsyncLocal<bool> AmbitoSinMensaje = new();

    public static bool CapturaSinMensajeEnCurso => AmbitoSinMensaje.Value;

    public static void Ejecutar(Action capturar)
    {
        var anterior = AmbitoSinMensaje.Value;
        AmbitoSinMensaje.Value = true;
        try
        {
            capturar();
        }
        finally
        {
            AmbitoSinMensaje.Value = anterior;
        }
    }
}
