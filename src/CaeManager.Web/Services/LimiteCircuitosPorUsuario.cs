using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server.Circuits;
using Microsoft.Extensions.Options;

namespace CaeManager.Web.Services;

/// <summary>
/// Topes de los circuitos de Blazor Server y de sus conexiones en <c>/_blazor</c> (sección
/// <c>RateLimiting:Blazor</c>; OWASP ASVS 4.0.3 V11.1.4 y API4:2023). Sin ellos, un usuario autenticado podía abrir
/// circuitos sin fin y agotar el contenedor: con las reservas de memoria de documentos (#1987), unos 50 circuitos
/// subiendo a la vez agotan el presupuesto que comparten todos los Tenants.
///
/// <para>
/// <b>Por qué estas cifras.</b> No hay una decisión de producto sobre cuántas pestañas abre una persona; son valores
/// técnicos prudentes y configurables. Diez circuitos por usuario cubren con holgura el uso normal (varias pestañas
/// de la misma sesión) y dejan a una sola persona en la quinta parte de esos 50 circuitos; en RAM propia del circuito,
/// unos 18 MB (1,8 MB por circuito, medido con <c>tools/CargaCircuitos</c>). Veinte conexiones simultáneas son dos por
/// circuito: los transportes de respaldo (sondeo largo, SSE) mantienen a la vez la petición que recibe y la que
/// envía. Sesenta conexiones nuevas por minuto absorben la reconexión de diez pestañas tras un corte de red.
/// </para>
/// </summary>
public sealed class OpcionesLimiteCircuitos
{
    public const string Seccion = "RateLimiting:Blazor";

    /// <summary>Circuitos vivos a la vez (conectados o retenidos tras desconectarse) por usuario autenticado.</summary>
    public int CircuitosPorUsuario { get; set; } = 10;

    /// <summary>Peticiones de transporte de <c>/_blazor</c> abiertas a la vez por usuario, o por IP si no hay sesión.</summary>
    public int ConexionesSimultaneas { get; set; } = 20;

    /// <summary>Conexiones nuevas (negociación o WebSocket sin negociar) por minuto, por usuario o por IP.</summary>
    public int NegociacionesPorMinuto { get; set; } = 60;

    public bool SonValidas() =>
        CircuitosPorUsuario > 0 && NegociacionesPorMinuto > 0 && ConexionesSimultaneas >= CircuitosPorUsuario;
}

/// <summary>
/// Cuenta, por proceso, los circuitos vivos de cada usuario autenticado. Singleton: lo comparten los
/// <see cref="AdmisionDelCircuito"/> de todos los circuitos. Vive en memoria, igual que los limitadores
/// HTTP: con dos ranuras sirviendo a la vez durante un relevo, cada una lleva su cuenta.
/// </summary>
public sealed class RegistroCircuitosPorUsuario
{
    private readonly Dictionary<string, int> _abiertos = new(StringComparer.Ordinal);
    private readonly Lock _cerrojo = new();

    /// <summary>
    /// Clave del tope: el Id del usuario autenticado, que es siempre el Actor real. El Workspace operativo derivado,
    /// la Sesión Privilegiada o el Tenant seleccionado viajan en otras coordenadas y no cambian la persona que abre
    /// el circuito, así que no abren cupos nuevos. Sin sesión, <c>null</c>: lo acota el limitador de <c>/_blazor</c> por IP.
    /// </summary>
    public static string? ClaveDelActorReal(ClaimsPrincipal? principal) =>
        principal?.Identity?.IsAuthenticated == true
        && Guid.TryParse(principal.FindFirst(ClaimTypes.NameIdentifier)?.Value, out var id)
        && id != Guid.Empty
            ? id.ToString("N")
            : null;

    /// <summary>Admite un circuito más si el usuario no llega ya al tope; si no lo admite, no cuenta nada.</summary>
    public bool TryAdmitir(string clave, int tope, out int abiertos)
    {
        lock (_cerrojo)
        {
            _abiertos.TryGetValue(clave, out abiertos);
            if (abiertos >= tope)
                return false;

            _abiertos[clave] = ++abiertos;
            return true;
        }
    }

    public void Liberar(string clave)
    {
        lock (_cerrojo)
        {
            if (!_abiertos.TryGetValue(clave, out var abiertos))
                return;

            if (abiertos <= 1)
                _abiertos.Remove(clave);
            else
                _abiertos[clave] = abiertos - 1;
        }
    }

    public int Abiertos(string clave)
    {
        lock (_cerrojo)
            return _abiertos.GetValueOrDefault(clave);
    }
}

/// <summary>Lo que <see cref="AdmisionDelCircuito.AlFijarPrincipal"/> decide sobre el principal que se instala.</summary>
public enum ResultadoAdmision
{
    /// <summary>El scope es el de una petición HTTP (prerenderizado SSR), no el de un circuito: no se cuenta nada.</summary>
    FueraDeCircuito,

    /// <summary>Primer principal del circuito: admitido en el tope (o anónimo, que no cuenta).</summary>
    Admitido,

    /// <summary>Reconexión con el mismo Actor real que se admitió.</summary>
    MismoActorReal,

    /// <summary>Reconexión con otro Actor real (o con uno cuando el circuito nació anónimo): el circuito no se traspasa.</summary>
    ActorRealDistinto,
}

/// <summary>
/// Admisión de un circuito en el tope de <see cref="OpcionesLimiteCircuitos.CircuitosPorUsuario"/>, y Actor real al
/// que queda ligado. Scoped, una por circuito; la resuelve <see cref="ProveedorAutenticacionRevalidada"/>, que la
/// consulta cada vez que el framework instala el principal del circuito.
///
/// <para>
/// <b>Por qué ahí y no en un <c>CircuitHandler</c>.</b> En ASP.NET Core 10 un circuito que nace sin componentes raíz
/// (<c>StartCircuit(..., "[]", ...)</c>, que es como arranca el navegador en una Blazor Web App) no resuelve sus
/// <c>CircuitHandler</c> hasta la primera <c>UpdateRootComponents</c>, ni los avisa al desecharse; un cliente que no la
/// envíe deja circuitos registrados que ningún handler ve. Lo único de la aplicación que el framework crea en el scope de
/// todo circuito al nacer es el <c>AuthenticationStateProvider</c>, porque <c>CircuitHost.SetCircuitUser</c> lo usa al
/// final de <c>CircuitFactory.CreateCircuitHostAsync</c> (llamado desde <c>StartCircuit</c> y <c>ResumeCircuit</c>) y
/// otra vez en <c>ConnectCircuit</c>. Lanzar al nacer hace que <c>StartCircuit</c> devuelva nulo y aborte la conexión sin
/// registrar el circuito; el desechado del scope, que el framework hace al retirarlo, libera el hueco.
/// </para>
///
/// <para>
/// <b>Una reconexión no cambia de Actor real.</b> <see cref="FiltroCircuitosBlazor"/> rechaza el <c>ConnectCircuit</c>
/// de otro Actor real antes de que el framework traspase el transporte, que es lo que impide que B reciba los renders
/// pendientes de A. Si aun así llegara aquí (sin el filtro), el proveedor no traspasa ni recuenta el circuito: lo deja
/// anónimo y con la sesión invalidada, el mismo camino que una sesión que deja de valer.
/// </para>
///
/// <para>
/// <b>Devolución del hueco.</b> Una sola vez (<see cref="Liberar"/>), por el primero de tres caminos: el desechado del
/// scope, que el framework hace al retirar el circuito con <c>DisposeAsync</c>; <see cref="LiberacionDelCupoAlCerrarCircuito"/>
/// en los circuitos que resolvieron sus handlers; y <see cref="FiltroCircuitosBlazor"/> cuando el circuito sale del
/// registro sin <c>DisposeAsync</c> (reanudado sin <c>UpdateRootComponents</c> que expira, o pausa fallida), que en ese
/// caso desecha también el scope para cortar su bucle de revalidación. El filtro guarda el <see cref="HuecoDeCircuito"/>,
/// no esta admisión, que lleva el scope.
/// </para>
///
/// <para>
/// El prerenderizado SSR también instala el principal en este proveedor, pero en el scope de la petición
/// (<c>HttpContext.RequestServices</c>): ese no es un circuito y no cuenta. El scope de un circuito es siempre uno nuevo,
/// distinto del de la petición de <c>/_blazor</c> que lo abre.
/// </para>
/// </summary>
public sealed class AdmisionDelCircuito(
    RegistroCircuitosPorUsuario registro,
    IOptions<OpcionesLimiteCircuitos> opciones,
    ILogger<AdmisionDelCircuito> logger,
    IServiceProvider ambito,
    IHttpContextAccessor? peticion = null) : IDisposable
{
    private readonly Lock _cerrojo = new();
    private bool _nacido;
    private string? _admitido;
    private HuecoDeCircuito? _hueco;

    /// <summary>
    /// Decide sobre el principal que el framework va a instalar en el circuito. El primero admite o, si el usuario ya
    /// llega al tope, lanza <see cref="LimiteCircuitosExcedidoException"/> sin contar nada. Los siguientes
    /// (reconexiones) solo comparan el Actor real con el admitido.
    /// </summary>
    public ResultadoAdmision AlFijarPrincipal(Task<AuthenticationState> estado)
    {
        if (EsElScopeDeUnaPeticionHttp())
            return ResultadoAdmision.FueraDeCircuito;

        // El framework siempre la pasa resuelta (Task.FromResult). Si no, no se puede saber a quién contar: falla cerrado.
        if (!estado.IsCompletedSuccessfully)
            throw new InvalidOperationException("El principal del circuito tiene que llegar ya resuelto.");

        var clave = RegistroCircuitosPorUsuario.ClaveDelActorReal(estado.Result.User);
        lock (_cerrojo)
        {
            if (_nacido)
                return string.Equals(clave, _admitido, StringComparison.Ordinal)
                    ? ResultadoAdmision.MismoActorReal
                    : ResultadoAdmision.ActorRealDistinto;

            _nacido = true;
            if (clave is not null)
            {
                var tope = opciones.Value.CircuitosPorUsuario;
                if (!registro.TryAdmitir(clave, tope, out var abiertos))
                {
                    // Sin Id de usuario, de circuito ni IP: el registro dice que el tope actúa, no a quién.
                    logger.LogWarning(
                        "Circuito de Blazor rechazado por el tope de circuitos por usuario: {Abiertos} abiertos, tope {Tope}",
                        abiertos, tope);
                    throw new LimiteCircuitosExcedidoException("Tope de circuitos por usuario alcanzado.");
                }

                _admitido = clave;
            }

            // El filtro del hub que envuelve este nacimiento devuelve el hueco si el framework retira el circuito sin
            // desechar su scope (ver FiltroCircuitosBlazor). Recibe el hueco y una referencia débil al scope, no esta
            // admisión: el filtro es singleton y no debe retener el circuito.
            _hueco = new HuecoDeCircuito(registro, clave);
            NacimientoDeCircuito.Actual?.Registrar(_hueco, ambito);
            return ResultadoAdmision.Admitido;
        }
    }

    /// <summary>El framework desecha el scope al retirar el circuito: libera el hueco (una sola vez en total).</summary>
    public void Dispose() => Liberar();

    /// <summary>
    /// Devuelve el hueco una sola vez, la llame quien la llame: <see cref="LiberacionDelCupoAlCerrarCircuito"/> al cerrar
    /// el circuito, el desechado del scope o <see cref="FiltroCircuitosBlazor"/> cuando el circuito ya no puede volver.
    /// </summary>
    public void Liberar()
    {
        HuecoDeCircuito? hueco;
        lock (_cerrojo)
        {
            _admitido = null;
            hueco = _hueco;
        }

        hueco?.Devolver();
    }

    private bool EsElScopeDeUnaPeticionHttp() =>
        peticion?.HttpContext?.RequestServices is { } servicios && ReferenceEquals(servicios, ambito);
}

/// <summary>
/// El hueco que un circuito admitido ocupa en <see cref="RegistroCircuitosPorUsuario"/>, y que se devuelve una sola vez
/// por el primero de sus caminos (<see cref="AdmisionDelCircuito.Liberar"/> o <see cref="FiltroCircuitosBlazor"/>).
/// Ligero a propósito: lo guarda el mapa singleton del filtro, así que solo lleva el registro (singleton), la clave del
/// Actor real (nula si el circuito nació sin sesión, que no cuenta) y el aviso al filtro; nunca el scope, la admisión ni
/// nada que enraíce el circuito.
/// </summary>
internal sealed class HuecoDeCircuito(RegistroCircuitosPorUsuario registro, string? clave)
{
    private readonly Lock _cerrojo = new();
    private bool _devuelto;
    private Action? _alDevolver;

    /// <summary>Devuelve el hueco y avisa; <c>true</c> solo para la llamada que lo devolvió.</summary>
    public bool Devolver()
    {
        Action? aviso;
        lock (_cerrojo)
        {
            if (_devuelto)
                return false;

            _devuelto = true;
            aviso = _alDevolver;
            _alDevolver = null;
        }

        if (clave is not null)
            registro.Liberar(clave);
        aviso?.Invoke();
        return true;
    }

    /// <summary>Apunta qué hacer cuando se devuelva; <c>false</c> (y no apunta nada) si ya se devolvió.</summary>
    public bool AlDevolver(Action aviso)
    {
        lock (_cerrojo)
        {
            if (_devuelto)
                return false;

            _alDevolver = aviso;
            return true;
        }
    }
}

/// <summary>
/// Segundo camino para devolver el hueco de <see cref="AdmisionDelCircuito"/>: el framework llama a
/// <see cref="OnCircuitClosedAsync"/> antes de desechar el scope, y el desechado de Microsoft.Extensions.DependencyInjection
/// se detiene en el primer servicio que lance al desecharse. Sin esto, un servicio de una pantalla que fallara al
/// desecharse dejaría el hueco ocupado hasta reiniciar el proceso. Solo actúa en los circuitos que resolvieron sus
/// handlers (los que recibieron <c>UpdateRootComponents</c>); en el resto queda el desechado del scope.
/// </summary>
public sealed class LiberacionDelCupoAlCerrarCircuito(AdmisionDelCircuito admision) : CircuitHandler
{
    public override Task OnCircuitClosedAsync(Circuit circuit, CancellationToken cancellationToken)
    {
        admision.Liberar();
        return Task.CompletedTask;
    }
}

/// <summary>
/// El usuario ya tiene abiertos tantos circuitos como admite <see cref="OpcionesLimiteCircuitos"/>. El mensaje es para
/// el registro del framework, no para la interfaz: sin errores detallados, el navegador solo ve la banda genérica.
/// </summary>
public sealed class LimiteCircuitosExcedidoException(string message) : Exception(message);
