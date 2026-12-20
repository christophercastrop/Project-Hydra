using CaeManager.Application.Common;
using CaeManager.Application.EstadoMaterializado.Frescura;

namespace CaeManager.Web.Components;

/// <summary>
/// Repinta una pantalla cuando cambia el estado materializado de un Tenant que su circuito ha leído (diseño del estado
/// materializado, § 13.11): escucha <see cref="CacheEstadoCircuito.CambioRecibido"/> y, en el despachador del componente
/// (<c>InvokeAsync</c>), vuelve a pedir sus datos y llama a <c>StateHasChanged</c>.
///
/// <para>
/// El aviso no trae datos: la relectura pasa por la consulta de siempre, con el contexto RLS y el alcance del usuario del
/// circuito, que <c>RaizInteractiva.EscucharCambiosDeEstado</c> vuelve a comprobar antes de releer: un aviso no enseña nada
/// con el alcance memoizado de quien ya perdió el acceso. La caché solo entrega avisos de los Tenants cuya versión
/// leyó este circuito.
/// </para>
///
/// <para>
/// Una ráfaga de avisos hace una sola relectura: el primero espera <see cref="Amortiguacion"/> antes de saltar al despachador
/// y los que llegan mientras tanto se suman a él. Varios avisos seguidos tampoco hacen varias relecturas a la vez: si llega
/// uno mientras se relee, se relee una vez más al acabar. Una pantalla con su propia carga en vuelo, que puede haber leído
/// antes del cambio, lo apunta y pide la relectura al terminar (<see cref="PedirRelectura"/>).
/// </para>
///
/// <para>
/// Al liberarlo se cancela la comprobación del acceso en vuelo; la lectura de la página la corta la propia página. Un fallo de la relectura se registra y la pantalla se queda con lo que ya
/// enseñaba; lo pedido mientras tanto se relee igual. Si se retira la selección de organización, lo pendiente de la anterior se
/// descarta.
/// </para>
/// </summary>
public sealed class RepintadoPorCambioDeEstado : IDisposable
{
    /// <summary>Lo que espera el primer aviso de una ráfaga antes de releer: los que lleguen entretanto no releen aparte.</summary>
    public static readonly TimeSpan Amortiguacion = TimeSpan.FromMilliseconds(250);

    private readonly CacheEstadoCircuito _cache;
    private readonly Func<Func<Task>, Task> _enDespachador;
    private readonly Func<CancellationToken, Task> _recargar;
    private readonly CancellationTokenSource _cancelacion = new();
    private readonly CancellationToken _alLiberar;
    private readonly Action<Exception> _registrarFallo;
    private bool _recargando;
    private readonly IAvisoSeleccionRetirada? _avisoRetirada;
    private readonly Action? _alRetirarse;
    private int _programado;
    // Cuántas selecciones se han retirado: lo pedido con otro número es de la selección anterior y no se lee.
    private int _seleccion;
    private int _seleccionDelProgramado;
    private int? _seleccionDelPendiente;
    private volatile bool _liberado;

    private RepintadoPorCambioDeEstado(
        CacheEstadoCircuito cache, Func<Func<Task>, Task> enDespachador, Func<CancellationToken, Task> recargar, Action<Exception> registrarFallo,
        IAvisoSeleccionRetirada? avisoRetirada, Action? alRetirarse)
    {
        _cache = cache;
        _enDespachador = enDespachador;
        _recargar = recargar;
        _registrarFallo = registrarFallo;
        _alLiberar = _cancelacion.Token;
        _avisoRetirada = avisoRetirada;
        _alRetirarse = alRetirarse;
        _cache.CambioRecibido += AlCambiar;
        if (_avisoRetirada is not null) _avisoRetirada.TenantSeleccionadoRetirado += AlRetirarseLaSeleccion;
    }

    /// <summary>
    /// Empieza a escuchar. Sin caché en el ámbito (un test que no la registra, un ámbito sin circuito) no escucha nada y
    /// devuelve <c>null</c>.
    /// </summary>
    /// <param name="enDespachador">El <c>InvokeAsync</c> del componente.</param>
    /// <param name="recargar">Vuelve a pedir los datos y repinta (<c>StateHasChanged</c>); corre en el despachador. Su cancelación es la de <see cref="Dispose"/>.</param>
    /// <param name="alRetirarse">Se retiró la selección de organización; corre en el hilo de quien la retira.</param>
    public static RepintadoPorCambioDeEstado? Escuchar(
        CacheEstadoCircuito? cache, Func<Func<Task>, Task> enDespachador, Func<CancellationToken, Task> recargar, Action<Exception> registrarFallo,
        IAvisoSeleccionRetirada? avisoRetirada = null, Action? alRetirarse = null)
    {
        ArgumentNullException.ThrowIfNull(enDespachador);
        ArgumentNullException.ThrowIfNull(recargar);
        ArgumentNullException.ThrowIfNull(registrarFallo);
        return cache is null ? null : new RepintadoPorCambioDeEstado(cache, enDespachador, recargar, registrarFallo, avisoRetirada, alRetirarse);
    }

    /// <summary>
    /// Relee como si hubiera llegado un aviso. La usa la pantalla que apuntó un aviso mientras tenía su propia carga en vuelo
    /// y no lo atendió, al terminar esa carga.
    /// </summary>
    public void PedirRelectura() => Programar();

    public void Dispose()
    {
        if (_liberado)
            return;
        _liberado = true;
        _cache.CambioRecibido -= AlCambiar;
        if (_avisoRetirada is not null) _avisoRetirada.TenantSeleccionadoRetirado -= AlRetirarseLaSeleccion;
        _cancelacion.Cancel();
        _cancelacion.Dispose();
    }

    // Corre en el hilo de quien publicó el aviso (tras el COMMIT de otra petición o de otro circuito): solo programa la
    // relectura, sin esperar, para no retener a quien publicó.
    private void AlCambiar(AvisoCambioEstado aviso) => Programar();

    private void AlRetirarseLaSeleccion(Guid retirado)
    {
        Interlocked.Increment(ref _seleccion);
        _alRetirarse?.Invoke();
    }

    private void Programar()
    {
        // Antes de mirar si ya hay una programada: si lo de ahora es de otra selección, esa espera pasa a ser suya.
        Volatile.Write(ref _seleccionDelProgramado, Volatile.Read(ref _seleccion));
        if (_liberado || Interlocked.Exchange(ref _programado, 1) == 1)
            return;
        _ = SaltarAlDespachadorAsync();
    }

    private async Task SaltarAlDespachadorAsync()
    {
        try
        {
            await Task.Delay(Amortiguacion);
            // Desde aquí, un aviso nuevo programa otra relectura: esta puede haber empezado a leer antes de su cambio.
            Volatile.Write(ref _programado, 0);
            var seleccion = Volatile.Read(ref _seleccionDelProgramado);
            if (_liberado || seleccion != Volatile.Read(ref _seleccion))
                return;
            await _enDespachador(() => RecargarAsync(seleccion));
        }
        catch (Exception excepcion) when (excepcion is ObjectDisposedException or OperationCanceledException)
        {
            // El circuito se cerró entre el aviso y el salto: no hay nada que repintar.
        }
        catch (Exception excepcion)
        {
            _registrarFallo(excepcion);
        }
    }

    // En el despachador: un solo hilo lógico, así que las dos marcas no necesitan cerrojo.
    private async Task RecargarAsync(int seleccion)
    {
        if (_liberado || seleccion != Volatile.Read(ref _seleccion))
            return;
        if (_recargando)
        {
            _seleccionDelPendiente = seleccion;
            return;
        }

        _recargando = true;
        try
        {
            do
            {
                _seleccionDelPendiente = null;
                try
                {
                    await _recargar(_alLiberar);
                }
                catch (OperationCanceledException) when (_liberado)
                {
                    // La pantalla se retiró mientras releía.
                }
                catch (Exception excepcion)
                {
                    // Lo que haya llegado mientras tanto se relee igual.
                    _registrarFallo(excepcion);
                }
            }
            while (_seleccionDelPendiente == Volatile.Read(ref _seleccion) && !_liberado);
        }
        finally
        {
            _recargando = false;
        }
    }
}
