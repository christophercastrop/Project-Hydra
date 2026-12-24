namespace CaeManager.Web.Components.DesignSystem;

/// <summary>
/// Cuándo <see cref="Drawer"/> y <see cref="Modal"/> dejan cerrar con una operación en curso (un guardado, una confirmación).
/// Al principio no: cerrar haría creer que no se guardó, cuando la orden ya enviada sigue. Pasado el umbral con el que
/// <see cref="BotonConEspera"/> avisa de que tarda, sí: si la respuesta no llega, la persona no puede quedarse encerrada.
/// El plazo vive aquí y no en el botón porque hay formularios sin «Guardar», y <see cref="DialogoConfirmacion"/> no lo usa.
/// Pública para poder probarla (sin InternalsVisibleTo en CaeManager.Web).
/// </summary>
public sealed class EsperaDeCierre(IServiceProvider servicios, Func<Action, Task> enElCircuito) : IDisposable
{
    private ITimer? _plazo;
    private int _ciclo;

    public bool EnCurso { get; private set; }
    public bool Tarda { get; private set; }
    public bool Bloquea => EnCurso && !Tarda;

    /// <summary>
    /// La persona ha cerrado sin esperar. Muchas pantallas rechazan <c>VisibleChanged(false)</c> mientras su operación sigue, para que
    /// el final de un guardado viejo no cierre un formulario nuevo. Entonces el contenedor se oculta sin desmontarse, y vuelve
    /// con lo escrito si la operación termina sin cerrarlo (p. ej. con un error).
    /// </summary>
    public bool Apartado { get; private set; }

    public void Apartar() => Apartado = EnCurso;
    public void Restituir() => Apartado = false;

    /// <summary>Cierto si la operación acaba de empezar o de terminar.</summary>
    public bool Actualizar(bool enCurso)
    {
        if (enCurso == EnCurso) return false;

        Dispose();
        EnCurso = enCurso;
        if (enCurso)
        {
            var ciclo = _ciclo;
            var reloj = servicios.GetService(typeof(TimeProvider)) as TimeProvider ?? TimeProvider.System;
            // El aviso de una operación anterior puede llegar con otra ya empezada: solo cuenta el de la suya.
            _plazo = reloj.CreateTimer(_ => _ = enElCircuito(() => Tarda |= ciclo == _ciclo), null,
                BotonConEspera.UmbralLentaPorDefecto, Timeout.InfiniteTimeSpan);
        }

        return true;
    }

    public void Dispose()
    {
        _ciclo++;
        EnCurso = Tarda = Apartado = false;
        _plazo?.Dispose();
        _plazo = null;
    }
}
