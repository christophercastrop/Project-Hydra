using CaeManager.Application.Common;
using CaeManager.Web.Recursos;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.Localization;
using Microsoft.JSInterop;

namespace CaeManager.Web.Documentos;

/// <summary>
/// La lectura a memoria del archivo elegido en un formulario que se abre y se cierra sin retirarse de la página. Leerlo
/// tarda, y mientras tanto el formulario se puede cerrar y abrir para otra cosa: solo vale la última elección hecha desde la
/// última llamada a <see cref="Olvidar"/>. Conserva la reserva de memoria del archivo mientras el formulario lo retiene
/// (<see cref="ArchivoSubidoReservado"/>), así que quien la usa llama también a <see cref="Olvidar"/> al retirarse.
/// </summary>
public sealed class LecturaDeArchivoElegido
{
    private CancellationTokenSource? _lectura;
    private ReservaMemoriaDocumentos? _reserva;

    /// <summary>Hay un archivo elegido que todavía no se ha leído entero: guardar ahora lo dejaría fuera.</summary>
    public bool EnCurso => _lectura is not null;

    /// <summary>El formulario se abre, se cierra o elige otra cosa: ni lo leído ni lo que se esté leyendo es ya de él.</summary>
    public void Olvidar()
    {
        var superada = _lectura;
        _lectura = null;
        SoltarReserva();
        superada?.Cancel();
    }

    /// <summary>Justo antes de enviar el contenido a guardar: el almacén reserva por su cuenta y no debe esperar a esta reserva.</summary>
    public void SoltarReserva()
    {
        _reserva?.Dispose();
        _reserva = null;
    }

    /// <summary>Tras guardar, solo se puede conservar la selección si vuelve a caber sin esperar.</summary>
    public bool Conservar(byte[]? contenido, IPresupuestoMemoriaDocumentos presupuesto)
    {
        if (contenido is null) return true;
        if (!presupuesto.TryReservar(contenido.LongLength, out var reserva)) return false;
        _reserva = reserva;
        return true;
    }

    /// <summary>
    /// Lee <paramref name="archivo"/> entero. Una lectura superada, por otra elección o por <see cref="Olvidar"/>, vuelve con
    /// <see cref="ArchivoLeido.Vigente"/> a <c>false</c> y no se aplica ni se avisa de ella, aunque haya fallado: al cerrarse el
    /// formulario, el navegador deja de servir el archivo.
    /// </summary>
    public async Task<ArchivoLeido> LeerAsync(
        IBrowserFile archivo, IPresupuestoMemoriaDocumentos presupuesto, IStringLocalizer<TextosComunes> textos)
    {
        ArgumentNullException.ThrowIfNull(archivo);
        ArgumentNullException.ThrowIfNull(textos);
        Olvidar();
        if (archivo.Size > LimitesArchivoSubido.TamanoMaximoBytes)
            return ArchivoLeido.ConError(textos["ArchivoSubidoSuperaMaximo", archivo.Name, LimitesArchivoSubido.TamanoMaximoMb]);

        using var lectura = new CancellationTokenSource();
        _lectura = lectura;
        try
        {
            var leido = await ArchivoSubidoReservado.LeerAsync(archivo, presupuesto, lectura.Token);
            if (_lectura != lectura)
            {
                leido.Dispose();
                return default;
            }

            _reserva = leido.Reserva;
            return new ArchivoLeido(Vigente: true, leido.Contenido, Error: null);
        }
        catch (Exception) when (_lectura != lectura)
        {
            return default;
        }
        catch (PresupuestoMemoriaAgotadoException)
        {
            return ArchivoLeido.ConError(PresupuestoMemoriaAgotadoException.MensajeUsuario);
        }
        catch (Exception ex) when (ex is IOException or JSException or OperationCanceledException or InvalidOperationException or TimeoutException)
        {
            return ArchivoLeido.ConError(textos["ArchivoSubidoNoLeido", archivo.Name]);
        }
        finally
        {
            if (_lectura == lectura)
                _lectura = null;
        }
    }
}

/// <param name="Vigente">Sigue siendo la elección del formulario abierto. Si no, no hay nada que hacer con ella.</param>
/// <param name="Contenido">Null si no se pudo leer.</param>
/// <param name="Error">Por qué no se pudo leer, para enseñarlo.</param>
public readonly record struct ArchivoLeido(bool Vigente, byte[]? Contenido, string? Error)
{
    public static ArchivoLeido ConError(string error) => new(Vigente: true, Contenido: null, error);
}
