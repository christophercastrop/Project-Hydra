namespace CaeManager.Infrastructure.HerramientasPdf;

/// <summary>
/// Unir, Dividir y la inspección previa a la firma en campo toman el único turno en exclusiva. Varias subidas pueden compartirlo con un límite de
/// montón por hijo según el peso del lote. La admisión y la degradación del grupo se serializan sin
/// mantener el cerrojo durante el arranque. Un hijo sin muerte confirmada conserva su fracción hasta el
/// reinicio e impide nuevas admisiones, incluidas las exclusivas.
/// </summary>
public sealed class LimitadorProcesosAislados(int capacidad)
{
    private readonly SemaphoreSlim _huecos = new(capacidad, capacidad);
    private volatile bool _degradado;
    private readonly object _cerrojo = new();
    private int _subidas;
    private long _bytesEnUso;

    // La primera subida toma el único hueco en exclusiva frente a Unir, Dividir y la firma en campo. La última lo devuelve.
    // Una retención degrada el grupo entero y deja el hueco ocupado, incluso si terminan las demás.
    internal TurnoProcesoAislado? IntentarSubida(int turnos, long bytes, long maximo, CancellationToken cancellationToken)
    {
        lock (_cerrojo)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_degradado || _subidas >= turnos || bytes > maximo - _bytesEnUso ||
                (_subidas == 0 && !_huecos.Wait(0)))
                return null;

            _subidas++;
            _bytesEnUso += bytes;
            return new TurnoProcesoAislado(this, bytes);
        }
    }

    internal void SoltarSubida(long bytes)
    {
        lock (_cerrojo)
        {
            _bytesEnUso -= bytes;
            if (--_subidas == 0)
                _huecos.Release();
        }
    }

    public int Capacidad { get; } = capacidad;

    public int Libres => _huecos.CurrentCount;

    /// <summary>Un hijo no se pudo confirmar terminado: hasta reiniciar la instancia no se lanza ningún proceso aislado más.</summary>
    public bool Degradado => _degradado;

    /// <summary>
    /// Un turno que se suelta al desecharlo, o <c>null</c> si no quedó hueco en <paramref name="esperaMaxima"/> o si el
    /// limitador está <see cref="Degradado"/> (entonces sin esperar). La espera se corta si el llamante cancela.
    /// </summary>
    public async Task<TurnoProcesoAislado?> EntrarAsync(TimeSpan esperaMaxima, CancellationToken cancellationToken)
    {
        if (_degradado)
            return null;

        if (!await _huecos.WaitAsync(esperaMaxima, cancellationToken))
            return null;

        // Pudo degradarse mientras se esperaba (con capacidad > 1 otro turno sigue soltándose).
        if (_degradado)
        {
            _huecos.Release();
            return null;
        }

        return new TurnoProcesoAislado(this);
    }

    internal void Soltar() => _huecos.Release();

    internal void Degradar()
    {
        lock (_cerrojo)
            _degradado = true;
    }
}

/// <summary>El hueco de un proceso aislado. Desecharlo lo suelta, una sola vez, salvo que se haya retenido.</summary>
public sealed class TurnoProcesoAislado : IDisposable
{
    private readonly LimitadorProcesosAislados _limitador;
    private int _cerrado;

    private readonly long? _bytesSubida;

    internal TurnoProcesoAislado(LimitadorProcesosAislados limitador, long? bytesSubida = null)
    {
        _limitador = limitador;
        _bytesSubida = bytesSubida;
    }

    /// <summary>
    /// El hijo de este turno quizá sigue vivo: el hueco no se devuelve nunca (ese hijo puede seguir gastando su límite de
    /// memoria) y el limitador queda <see cref="LimitadorProcesosAislados.Degradado"/>. Desechar el turno después no hace nada.
    /// </summary>
    public void RetenerPorHijoSinConfirmar()
    {
        _limitador.Degradar();
        Interlocked.Exchange(ref _cerrado, 1);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _cerrado, 1) != 0)
            return;
        if (_bytesSubida is long bytes)
            _limitador.SoltarSubida(bytes);
        else
            _limitador.Soltar();
    }
}
