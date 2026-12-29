using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace CaeManager.Infrastructure.FileStorage;

/// <summary>
/// Vuelca a disco los nombres de una carpeta. Volcar un fichero no asegura su nombre: tras crearlo o renombrarlo, una caída del
/// servidor puede perder la entrada de la carpeta aunque el contenido esté escrito. .NET no abre carpetas, así que en Linux se llama
/// a <c>fsync</c> del sistema.
/// </summary>
internal static class SincronizacionDeCarpeta
{
    private const int SoloLecturaYCerrarAlEjecutar = 0x80000; // O_RDONLY | O_CLOEXEC, igual en x64 y arm64
    private const int Interrumpida = 4;                       // EINTR
    private const int ArgumentoNoValido = 22;                 // EINVAL: el sistema de archivos no sincroniza carpetas

    /// <summary>
    /// Verdadero si los nombres quedan en disco. Falso donde no se puede pedir: fuera de Linux (en Windows no hay una llamada
    /// equivalente sin privilegios) o en un sistema de archivos que no lo admite. Cualquier otro fallo lanza.
    /// </summary>
    /// <exception cref="IOException">La carpeta no se pudo abrir o volcar: no se sabe si el nombre sobreviviría.</exception>
    public static bool Volcar(string carpeta)
    {
        if (!OperatingSystem.IsLinux())
            return false;

        int descriptor;
        do descriptor = Abrir(Encoding.UTF8.GetBytes(carpeta + '\0'), SoloLecturaYCerrarAlEjecutar);
        while (descriptor < 0 && Marshal.GetLastPInvokeError() == Interrumpida);
        if (descriptor < 0)
            throw Fallo("abrir", Marshal.GetLastPInvokeError());

        try
        {
            while (Fsync(descriptor) != 0)
                if (!HayQueRepetir(Marshal.GetLastPInvokeError()))
                    return false;
            return true;
        }
        finally
        {
            _ = Cerrar(descriptor);
        }
    }

    /// <summary>
    /// Qué hacer con un volcado que ha fallado: repetirlo si lo interrumpió una señal, seguir sin él si el sistema de archivos no
    /// lo admite, y con cualquier otro código lanzar, también con uno que no se conozca.
    /// </summary>
    internal static bool HayQueRepetir(int codigo) => codigo switch
    {
        Interrumpida => true,
        ArgumentoNoValido => false,
        _ => throw Fallo("volcar a disco", codigo)
    };

    /// <summary>Sin la ruta: los mensajes de error acaban en los registros.</summary>
    private static IOException Fallo(string accion, int codigo) =>
        new($"No se pudo {accion} una carpeta del almacén (código {codigo}).", new Win32Exception(codigo));

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int Abrir(byte[] ruta, int modo);

    [DllImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static extern int Fsync(int descriptor);

    [DllImport("libc", EntryPoint = "close", SetLastError = true)]
    private static extern int Cerrar(int descriptor);
}
