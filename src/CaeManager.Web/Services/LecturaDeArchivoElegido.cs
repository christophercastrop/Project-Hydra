using Microsoft.AspNetCore.Components.Forms;

namespace CaeManager.Web.Services;

/// <summary>
/// La lectura a memoria del archivo elegido en un formulario que se abre y se cierra sin retirarse de la página. Leerlo
/// tarda, y mientras tanto el formulario se puede cerrar y abrir para otra cosa: solo vale la última elección hecha desde
/// la última llamada a <see cref="Olvidar"/>.
/// </summary>
public sealed class LecturaDeArchivoElegido
{
    private int _turno;

    /// <summary>Hay un archivo elegido que todavía no se ha leído entero: guardar ahora lo dejaría fuera.</summary>
    public bool EnCurso { get; private set; }

    /// <summary>El formulario se abre o se cierra: lo que se estuviera leyendo ya no es de él.</summary>
    public void Olvidar()
    {
        _turno++;
        EnCurso = false;
    }

    /// <summary>
    /// Lee <paramref name="archivo"/> entero. Una lectura superada, por otra elección o por <see cref="Olvidar"/>, vuelve con
    /// <see cref="ArchivoLeido.Vigente"/> a <c>false</c> y no se aplica ni se avisa de ella, aunque haya fallado: al cerrarse el
    /// formulario, el navegador deja de servir el archivo.
    /// </summary>
    public async Task<ArchivoLeido> LeerAsync(IBrowserFile archivo, long maximoBytes)
    {
        ArgumentNullException.ThrowIfNull(archivo);
        var turno = ++_turno;
        EnCurso = true;
        byte[]? contenido;
        try
        {
            await using var flujo = archivo.OpenReadStream(maximoBytes);
            using var memoria = new MemoryStream();
            await flujo.CopyToAsync(memoria);
            contenido = memoria.ToArray();
        }
        catch (Exception)
        {
            contenido = null;
        }

        if (turno != _turno)
            return new ArchivoLeido(Vigente: false, Contenido: null);

        EnCurso = false;
        return new ArchivoLeido(Vigente: true, contenido);
    }
}

/// <param name="Vigente">Sigue siendo la elección del formulario abierto. Si no, no hay nada que hacer con ella.</param>
/// <param name="Contenido">Null si no se pudo leer.</param>
public readonly record struct ArchivoLeido(bool Vigente, byte[]? Contenido);
