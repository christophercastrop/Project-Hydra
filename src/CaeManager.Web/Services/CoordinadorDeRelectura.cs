using CaeManager.Application.Common;
using Microsoft.AspNetCore.Components.Server.Circuits;

namespace CaeManager.Web.Services;

/// <summary>En qué situación está lo que enseña el circuito respecto del alcance de la persona.</summary>
public enum SituacionDeRelectura
{
    /// <summary>La última comprobación salió bien, o todavía no ha hecho falta ninguna.</summary>
    AlDia,

    /// <summary>No se pudo comprobar el alcance: se conserva lo que había y se dice, hasta que se recargue la página.</summary>
    SinCargar,

    /// <summary>La persona ha perdido alcance o selección: se oculta todo, no se relee nada más y la página se recarga.</summary>
    Retirado,

    /// <summary>
    /// Se oculta todo como en <see cref="Retirado"/>, pero la página solo se recarga si la persona lo pide: no se sabe si la
    /// selección sigue autorizada, o la denegación no viene de una huella autorizada y recargar sola podría repetirse sin fin.
    /// </summary>
    Bloqueado
}

/// <summary>Lo que dice una comprobación de la selección del circuito. Un fallo no es una denegación.</summary>
public enum EstadoDeLaSeleccion
{
    Vigente,
    Denegada,
    SinComprobar
}

/// <summary>
/// El único paso, en cada circuito, entre lo que pide una relectura que la persona no ha pedido (un cambio de estado
/// documental, un mensaje, un reloj) y la relectura. Guarda la <see cref="HuellaDeAlcance"/> con la que se pintó y, antes de
/// cada relectura, la vuelve a calcular sin memoria:
/// <list type="bullet">
/// <item>igual o mayor: se guarda la nueva y se relee;</item>
/// <item>menor, o de otra cuenta: no se relee, se oculta todo y la página entera se vuelve a pedir (<c>AccesoRetirado</c>);</item>
/// <item>sin poder comprobar la selección: no se relee y se oculta todo, sin recargar (<c>AccesoRetirado</c>);</item>
/// <item>sin poder calcular lo demás: no se relee y se avisa (<c>BandaCambiosSinCargar</c>), sin reintentos.</item>
/// </list>
///
/// <para>
/// <b>Un alcance calculado antes de un aviso no vale para releer por él.</b> Cada aviso se anota al recibirlo
/// (<see cref="AnotarAviso"/>) y la comprobación solo sirve si no ha llegado otro desde que empezó. Varias pantallas con el
/// mismo aviso comparten la comprobación, y entre dos seguidas pasan al menos <see cref="IntervaloMinimo"/>: una ráfaga que no
/// cesa retrasa la relectura, pero no satura la base.
/// </para>
///
/// <para>
/// Límites: los listados del Tenant TEC (<c>RefrescoListado</c>) siguen con su propio reloj y su propia retirada, sin pasar por
/// aquí. Una relectura ya empezada puede terminar de pintarse con el alcance que tenía; el aviso siguiente o un reloj lo
/// detectan. Lo que pide la propia persona sigue con el alcance memoizado de siempre (60 s como máximo).
/// </para>
/// </summary>
public sealed class CoordinadorDeRelectura : IDisposable
{
    public static readonly TimeSpan IntervaloMinimo = TimeSpan.FromMilliseconds(250);

    private readonly ILectorHuellaDeAlcance _lector;
    private readonly PuertaAccesoDatos _puerta;
    private readonly ILogger<CoordinadorDeRelectura> _registro;
    private readonly TimeProvider _reloj;
    private readonly IAvisoSeleccionRetirada? _avisoRetirada;
    private readonly SemaphoreSlim _turno = new(1, 1);
    private readonly object _cerrojo = new();
    private HuellaDeAlcance? _huella;
    private SituacionDeRelectura _situacion;
    private long _avisos;
    private long _avisosComprobados = -1;
    private bool _comprobacionValida;
    private long? _finDeLaUltima;

    public CoordinadorDeRelectura(
        ILectorHuellaDeAlcance lector, PuertaAccesoDatos puerta, ITenantActual tenantActual, ILogger<CoordinadorDeRelectura> registro,
        TimeProvider? reloj = null)
    {
        _reloj = reloj ?? TimeProvider.System;
        _lector = lector;
        _puerta = puerta;
        _registro = registro;
        _avisoRetirada = tenantActual as IAvisoSeleccionRetirada;
        if (_avisoRetirada is not null) _avisoRetirada.TenantSeleccionadoRetirado += AlRetirarseLaSeleccion;
    }

    public SituacionDeRelectura Situacion
    {
        get { lock (_cerrojo) return _situacion; }
    }

    /// <summary>Cambió <see cref="Situacion"/>. Corre en el hilo de quien la cambia, no en el despachador del componente.</summary>
    public event Action? SituacionCambiada;

    /// <summary>Cuántos avisos se han anotado.</summary>
    public long AvisosAnotados => Volatile.Read(ref _avisos);

    /// <summary>Ha llegado un aviso, o le toca a un reloj. Se llama al recibirlo, antes de esperar nada.</summary>
    public void AnotarAviso() => Interlocked.Increment(ref _avisos);

    /// <summary>
    /// Guarda la huella con la que se va a pintar, al abrir el circuito. Si no se puede calcular, el primer aviso no tendrá
    /// con qué comparar y la página lo dirá en vez de releer.
    /// </summary>
    public async Task GuardarHuellaInicialAsync()
    {
        await _turno.WaitAsync();
        try
        {
            _huella ??= await _lector.LeerAsync(descartarMemoria: false);
        }
        catch (Exception excepcion)
        {
            if (!_puerta.Cerrada) RegistrarFallo(excepcion);
        }
        finally
        {
            _turno.Release();
        }
    }

    /// <summary>
    /// Comprueba el alcance y, si no ha menguado, llama a <paramref name="releer"/>. Un fallo de la comprobación no sale de
    /// aquí; uno de <paramref name="releer"/>, sí.
    /// </summary>
    /// <returns>Si se ha releído.</returns>
    public async Task<bool> ReleerAsync(Func<Task> releer)
    {
        ArgumentNullException.ThrowIfNull(releer);
        do
        {
            if (!await ComprobarAsync()) return false;
        }
        // Entre el fin de la comprobación y este punto, ya en el despachador, puede haber llegado otro aviso.
        while (Volatile.Read(ref _avisosComprobados) != AvisosAnotados);

        if (Situacion >= SituacionDeRelectura.Retirado) return false;
        await releer();
        return true;
    }

    private async Task<bool> ComprobarAsync()
    {
        await _turno.WaitAsync();
        try
        {
            while (Situacion < SituacionDeRelectura.Retirado)
            {
                if (_avisosComprobados == AvisosAnotados) return _comprobacionValida;
                await EsperarElIntervaloAsync();

                var avisos = AvisosAnotados;
                var valida = await CompararAsync();
                _finDeLaUltima = _reloj.GetTimestamp();
                if (avisos != AvisosAnotados) continue;

                _comprobacionValida = valida;
                Volatile.Write(ref _avisosComprobados, avisos);
                return valida;
            }

            return false;
        }
        finally
        {
            _turno.Release();
        }
    }

    private async Task EsperarElIntervaloAsync()
    {
        if (_finDeLaUltima is not { } fin || IntervaloMinimo - _reloj.GetElapsedTime(fin) is not { Ticks: > 0 } falta) return;
        // Con el circuito cerrándose se sigue sin esperar: la lectura encuentra la puerta cerrada.
        await Task.Delay(falta, _reloj, _puerta.AlCerrarse).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    private async Task<bool> CompararAsync()
    {
        HuellaDeAlcance actual;
        try
        {
            actual = await _lector.LeerAsync(descartarMemoria: true);
        }
        catch (Exception excepcion)
        {
            // El circuito se cierra: ni es un fallo ni hay a quién decírselo.
            if (_puerta.Cerrada) return false;
            RegistrarFallo(excepcion);
            if (excepcion is SeleccionSinComprobarException) AlRevalidarLaSeleccion(EstadoDeLaSeleccion.SinComprobar);
            else Pasar(SituacionDeRelectura.SinCargar);
            return false;
        }

        if (_huella is not { } anterior)
        {
            if (actual.Autorizada) Pasar(SituacionDeRelectura.SinCargar);
            else AlRevalidarLaSeleccion(EstadoDeLaSeleccion.Denegada);
            return false;
        }

        if (!actual.CubreA(anterior))
        {
            Pasar(AlPerderAlcanceDesde(anterior));
            return false;
        }

        _huella = actual;
        return true;
    }

    /// <summary>
    /// La página solo se recarga sola desde una huella que estaba autorizada: si ya se pintó sin autorización, o no se sabe,
    /// recargar sola podría repetirse sin fin.
    /// </summary>
    private static SituacionDeRelectura AlPerderAlcanceDesde(HuellaDeAlcance? anterior) =>
        anterior is { Autorizada: true } ? SituacionDeRelectura.Retirado : SituacionDeRelectura.Bloqueado;

    /// <summary>
    /// Lo que se sabe de la selección, por el ciclo del circuito (<see cref="RevalidacionCircuitoActivoHandler"/>) o por un
    /// aviso. El ciclo lo dice antes de retirarla: una que no se pudo comprobar bloquea, y la retirada que viene detrás ya no
    /// la convierte en recarga.
    /// </summary>
    public void AlRevalidarLaSeleccion(EstadoDeLaSeleccion estado)
    {
        if (estado == EstadoDeLaSeleccion.Denegada) Pasar(AlPerderAlcanceDesde(_huella));
        else if (estado == EstadoDeLaSeleccion.SinComprobar) Pasar(SituacionDeRelectura.Bloqueado);
    }

    private void AlRetirarseLaSeleccion(Guid retirado) => AlRevalidarLaSeleccion(EstadoDeLaSeleccion.Denegada);

    /// <summary>
    /// La situación solo empeora, y las dos que ocultan la página son finales: un fallo posterior no quita la recarga a una
    /// denegación ya comprobada, ni al revés. Se sale de ellas recargando la página, que abre otro circuito.
    /// </summary>
    private void Pasar(SituacionDeRelectura situacion)
    {
        lock (_cerrojo)
        {
            if (situacion <= _situacion || _situacion >= SituacionDeRelectura.Retirado) return;
            _situacion = situacion;
        }

        SituacionCambiada?.Invoke();
    }

    // Solo el tipo: el mensaje puede llevar datos de la consulta.
    private void RegistrarFallo(Exception excepcion) =>
        _registro.LogWarning("No se pudo calcular el alcance del circuito ({TipoError}); no se relee.",
            (excepcion is SeleccionSinComprobarException { InnerException: { } causa } ? causa : excepcion).GetType().Name);

    public void Dispose()
    {
        if (_avisoRetirada is not null) _avisoRetirada.TenantSeleccionadoRetirado -= AlRetirarseLaSeleccion;
    }
}

/// <summary>
/// Guarda la huella antes de pintar el primer componente. Va después de <see cref="RevalidacionCircuitoActivoHandler"/>, que
/// fija la selección del circuito mientras hay <c>HttpContext</c>.
/// </summary>
public sealed class HuellaDelCircuitoHandler(CoordinadorDeRelectura coordinador) : CircuitHandler
{
    public override int Order => 1;

    public override Task OnCircuitOpenedAsync(Circuit circuit, CancellationToken cancellationToken) =>
        coordinador.GuardarHuellaInicialAsync();
}

/// <summary>
/// Las relecturas que una pantalla no ha pedido, de una en una y siempre por el <see cref="CoordinadorDeRelectura"/>. Lo que
/// llega durante una deja pendiente una sola vuelta más, que se hace también si la anterior falló. Corre en el despachador del
/// componente: un solo hilo lógico, sin cerrojo.
/// </summary>
public sealed class RelecturaAutomatica(CoordinadorDeRelectura coordinador, Func<Task> releer, Action<Exception> registrarFallo)
{
    private bool _enCurso;
    private bool _pendiente;
    private volatile bool _liberada;

    public void Liberar() => _liberada = true;

    public async Task PedirAsync()
    {
        if (_liberada) return;
        if (_enCurso)
        {
            _pendiente = true;
            return;
        }

        _enCurso = true;
        try
        {
            do
            {
                _pendiente = false;
                try
                {
                    await coordinador.ReleerAsync(() => _liberada ? Task.CompletedTask : releer());
                }
                catch (OperationCanceledException)
                {
                    // La pantalla se retiró mientras releía.
                }
                catch (Exception excepcion)
                {
                    registrarFallo(excepcion);
                }
            }
            while (_pendiente && !_liberada);
        }
        finally
        {
            _enCurso = false;
        }
    }
}
