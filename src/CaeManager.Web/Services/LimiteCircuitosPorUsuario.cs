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
/// <see cref="LimiteCircuitosPorUsuarioHandler"/> de todos los circuitos. Vive en memoria, igual que los limitadores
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

/// <summary>
/// Rechaza el circuito que pasaría del tope de <see cref="OpcionesLimiteCircuitos.CircuitosPorUsuario"/>. Lanzar en
/// <see cref="OnCircuitOpenedAsync"/> es el rechazo que ofrece el framework: en ASP.NET Core 10 esos handlers corren en
/// la primera actualización de componentes raíz, que con la excepción no añade ninguno, avisa al navegador y entrega el
/// error al registro de circuitos para retirarlo. Como eso no se prueba en este repositorio y depende del orden en que
/// el framework retira el circuito, el rechazado además descarta toda su actividad entrante
/// (<see cref="CreateInboundActivityHandler"/>): una segunda actualización enviada a mano por la misma conexión no llega
/// a pintar nada. El resto de handlers se abren y se cierran igual (el framework los recorre todos y reúne las
/// excepciones), así que su contabilidad no se descuadra. Un circuito rechazado no se contó y su cierre no libera hueco.
///
/// <para>
/// Scoped, uno por circuito: lee el principal del propio circuito y recuerda si lo admitió. El cierre y el desechado
/// del scope liberan una sola vez, para que un circuito que no llegara a cerrarse no deje el hueco ocupado.
/// </para>
/// </summary>
public sealed class LimiteCircuitosPorUsuarioHandler(
    AuthenticationStateProvider autenticacion,
    RegistroCircuitosPorUsuario registro,
    IOptions<OpcionesLimiteCircuitos> opciones,
    ILogger<LimiteCircuitosPorUsuarioHandler> logger) : CircuitHandler, IDisposable
{
    private string? _admitido;
    private volatile bool _rechazado;

    public override Func<CircuitInboundActivityContext, Task> CreateInboundActivityHandler(
        Func<CircuitInboundActivityContext, Task> next) =>
        contexto => _rechazado ? Task.CompletedTask : next(contexto);

    public override async Task OnCircuitOpenedAsync(Circuit circuit, CancellationToken cancellationToken)
    {
        var estado = await autenticacion.GetAuthenticationStateAsync();
        if (RegistroCircuitosPorUsuario.ClaveDelActorReal(estado.User) is not { } clave)
            return;

        var tope = opciones.Value.CircuitosPorUsuario;
        if (!registro.TryAdmitir(clave, tope, out var abiertos))
        {
            _rechazado = true;
            // Sin Id de usuario, de circuito ni IP: el registro dice que el tope actúa, no a quién.
            logger.LogWarning(
                "Circuito de Blazor rechazado por el tope de circuitos por usuario: {Abiertos} abiertos, tope {Tope}",
                abiertos, tope);
            throw new LimiteCircuitosExcedidoException("Tope de circuitos por usuario alcanzado.");
        }

        _admitido = clave;
    }

    public override Task OnCircuitClosedAsync(Circuit circuit, CancellationToken cancellationToken)
    {
        Liberar();
        return Task.CompletedTask;
    }

    public void Dispose() => Liberar();

    private void Liberar()
    {
        if (Interlocked.Exchange(ref _admitido, null) is { } clave)
            registro.Liberar(clave);
    }
}

/// <summary>
/// El usuario ya tiene abiertos tantos circuitos como admite <see cref="OpcionesLimiteCircuitos"/>. El mensaje es para
/// el registro del framework, no para la interfaz: sin errores detallados, el navegador solo ve la banda genérica.
/// </summary>
public sealed class LimiteCircuitosExcedidoException(string message) : Exception(message);
