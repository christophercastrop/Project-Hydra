using CaeManager.Application.EstadoMaterializado.Frescura;
using CaeManager.Web.Services;

namespace CaeManager.Web.Components;

/// <summary>
/// Repinta una pantalla cuando cambia el estado materializado de un Tenant que su circuito ha leído (diseño del estado
/// materializado, § 13.11): escucha <see cref="CacheEstadoCircuito.CambioRecibido"/> y, en el despachador del componente
/// (<c>InvokeAsync</c>), vuelve a pedir sus datos y llama a <c>StateHasChanged</c>.
///
/// <para>
/// El aviso no trae datos: la relectura pasa por la consulta de siempre, con el contexto RLS y el alcance del usuario del
/// circuito, que el <see cref="CoordinadorDeRelectura"/> vuelve a calcular antes. La caché solo entrega avisos de los Tenants
/// cuya versión leyó este circuito.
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
/// Un fallo de la relectura se registra y la pantalla se queda con lo que ya enseñaba; la siguiente lectura lo corrige.
/// </para>
/// </summary>
public sealed class RepintadoPorCambioDeEstado : IDisposable
{
    /// <summary>Lo que espera el primer aviso de una ráfaga antes de releer: los que lleguen entretanto no releen aparte.</summary>
    public static readonly TimeSpan Amortiguacion = TimeSpan.FromMilliseconds(250);

    private readonly CacheEstadoCircuito _cache;
    private readonly Func<Func<Task>, Task> _enDespachador;
    private readonly CoordinadorDeRelectura _coordinador;
    private readonly RelecturaAutomatica _relectura;
    private readonly Action<Exception> _registrarFallo;
    private int _programado;
    private volatile bool _liberado;

    private RepintadoPorCambioDeEstado(
        CacheEstadoCircuito cache, CoordinadorDeRelectura coordinador, Func<Func<Task>, Task> enDespachador, Func<Task> recargar,
        Action<Exception> registrarFallo)
    {
        _cache = cache;
        _coordinador = coordinador;
        _enDespachador = enDespachador;
        _relectura = new RelecturaAutomatica(coordinador, recargar, registrarFallo);
        _registrarFallo = registrarFallo;
        _cache.CambioRecibido += AlCambiar;
    }

    /// <summary>
    /// Empieza a escuchar. Sin caché en el ámbito (un test que no la registra, un ámbito sin circuito) no escucha nada y
    /// devuelve <c>null</c>.
    /// </summary>
    /// <param name="coordinador">El del circuito; solo se pide si hay caché que escuchar.</param>
    /// <param name="enDespachador">El <c>InvokeAsync</c> del componente.</param>
    /// <param name="recargar">Vuelve a pedir los datos y repinta (<c>StateHasChanged</c>); corre en el despachador.</param>
    public static RepintadoPorCambioDeEstado? Escuchar(
        CacheEstadoCircuito? cache, Func<CoordinadorDeRelectura> coordinador, Func<Func<Task>, Task> enDespachador,
        Func<Task> recargar, Action<Exception> registrarFallo)
    {
        ArgumentNullException.ThrowIfNull(coordinador);
        ArgumentNullException.ThrowIfNull(enDespachador);
        ArgumentNullException.ThrowIfNull(recargar);
        ArgumentNullException.ThrowIfNull(registrarFallo);
        return cache is null ? null : new RepintadoPorCambioDeEstado(cache, coordinador(), enDespachador, recargar, registrarFallo);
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
        _relectura.Liberar();
        _cache.CambioRecibido -= AlCambiar;
    }

    // Corre en el hilo de quien publicó el aviso (tras el COMMIT de otra petición o de otro circuito): solo programa la
    // relectura, sin esperar, para no retener a quien publicó.
    private void AlCambiar(AvisoCambioEstado aviso) => Programar();

    private void Programar()
    {
        if (_liberado)
            return;
        // Se anota al recibirlo y no al releer: lo que se esté comprobando ya no vale para este aviso.
        _coordinador.AnotarAviso();
        if (Interlocked.Exchange(ref _programado, 1) == 1)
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
            if (_liberado)
                return;
            await _enDespachador(_relectura.PedirAsync);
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
}
