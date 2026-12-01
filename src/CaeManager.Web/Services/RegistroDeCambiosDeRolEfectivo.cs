using System.Security.Claims;
using CaeManager.Infrastructure.Identity;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Internal;

namespace CaeManager.Web.Services;

/// <summary>
/// Lo que la línea de log de <see cref="RolEfectivoDelWorkspaceMiddleware"/> afirma sobre una sesión: con qué rol
/// opera el usuario el Tenant beneficiario efectivo, por qué Asignación de Operación y desde qué rol de sesión de
/// origen. Dos peticiones con el mismo hecho dirían exactamente lo mismo en el log.
/// </summary>
/// <param name="TenantBeneficiarioId">El Tenant beneficiario efectivo de la selección.</param>
/// <param name="AsignacionOperacionId">La Asignación de Operación de la selección; nula por la vía heredada.</param>
/// <param name="RolEfectivo">El rol puesto en el principal; nulo cuando se retiró (delegación que dejó de valer).</param>
/// <param name="RolDeSesion">El rol de la sesión en el Tenant de origen antes de sustituirlo.</param>
public readonly record struct SustitucionDeRolEfectivo(
    Guid TenantBeneficiarioId, Guid? AsignacionOperacionId, string? RolEfectivo, string? RolDeSesion);

/// <summary>
/// Decide si una sustitución de rol de <see cref="RolEfectivoDelWorkspaceMiddleware"/> es un <b>cambio</b> y, por
/// tanto, deja rastro en el log (E-05, decisión de Chris del 2026-12-01: «solo al cambiar»). Hasta entonces se
/// registraba en cada petición no estática de cada Operador CAE externo delegado, con sinks síncronos.
///
/// <para>
/// <b>Qué es un cambio (normativo).</b> Una sustitución es un cambio si es la primera que este proceso registra para
/// la sesión de autenticación, o si su <see cref="SustitucionDeRolEfectivo"/> —Tenant beneficiario efectivo, rol
/// efectivo, Asignación de Operación y rol de sesión de origen— difiere de la última registrada para esa sesión. La
/// sesión es el usuario y el <c>talveg:sid</c> de su inicio de sesión
/// (<see cref="SignInManagerCuentaDesactivada.ClaimSid"/>), no el usuario solo: dos sesiones del mismo usuario
/// registran cada una su línea. La retirada del rol (rol efectivo nulo) es un valor más del hecho: pasar de un rol a
/// ninguno, o de ninguno a uno, es un cambio y se registra.
/// </para>
///
/// <para>
/// <b>Por qué perder el estado da una línea de más.</b> El estado es solo la última sustitución registrada, en memoria
/// del proceso: sin persistencia, sin migraciones. Todo lo que puede perderlo —un reinicio, un proceso que nunca vio
/// la sesión, la caducidad de <see cref="Caducidad"/>, el desalojo por <see cref="Capacidad"/> o una entrada que no
/// cupo— deja la sesión <b>sin</b> registro previo, y una sesión sin registro previo registra. Solo se omite una
/// línea cuando este mismo proceso tiene anotado, para esta misma sesión, exactamente el mismo hecho. Un hecho se
/// anota después de entregar su línea al logger, y la comparación, la entrega y la anotación van bajo el cerrojo de
/// la sesión: dos peticiones simultáneas de la misma sesión en el mismo proceso se ordenan, y el orden de sus líneas
/// es el de sus anotaciones. Sesiones distintas no se esperan entre sí salvo que compartan franja de cerrojo
/// (<see cref="Franjas"/>, por el <c>talveg:sid</c>). Sin <c>talveg:sid</c> legible (la extensión del navegador, una
/// cookie anterior a la marca) no hay sesión que distinguir y se registra siempre, como antes de E-05.
/// </para>
///
/// <para>
/// <b>Los dos casos de una línea de menos.</b> Ninguno se puede cerrar sin estado compartido o sin saber si la
/// línea llegó a su destino, y E-05 excluye lo primero:
/// <list type="number">
/// <item>Dos procesos que atienden a la vez la misma sesión (el relevo azul/verde mientras drena la ranura saliente)
/// no comparten estado: si P1 registró A, P2 registró B y la sesión vuelve a A en P1, P1 no escribe la vuelta, y la
/// última línea de la sesión en el log agregado es la B de P2.</item>
/// <item>El logger no avisa cuando un sink pierde la línea (Serilog captura el fallo del sink y Seq descarta por
/// lotes): el hecho queda anotado aunque la línea no llegara. Antes de E-05, la petición siguiente lo compensaba.</item>
/// </list>
/// La caducidad es absoluta, no deslizante, para acotar los dos: la primera petición que pase por el middleware
/// después de <see cref="Caducidad"/> desde la última línea de la sesión en ese proceso vuelve a registrar el hecho
/// vigente, aunque no haya cambiado. No es una cota de reloj: un circuito de Blazor ya abierto no hace peticiones
/// HTTP, así que mientras viva no vuelve a pasar por aquí. Registrar después el hecho vigente tampoco recupera la
/// transición omitida, solo el estado.
/// </para>
///
/// <para>
/// <b>Qué no es.</b> No autoriza nada ni cambia la sustitución: el rol del principal se resuelve igual en cada
/// petición, se registre o no. Solo decide si la línea se escribe.
/// </para>
/// </summary>
public sealed class RegistroDeCambiosDeRolEfectivo : IDisposable
{
    /// <summary>
    /// Caducidad absoluta desde la última línea de la sesión en este proceso: la primera petición posterior vuelve a
    /// registrar la sustitución vigente aunque no haya cambiado. Acota los dos casos de una línea de menos.
    /// </summary>
    public static readonly TimeSpan Caducidad = TimeSpan.FromMinutes(10);

    /// <summary>Sesiones anotadas como mucho; por encima se desalojan y, al volver, registran de nuevo.</summary>
    public const int Capacidad = 10_000;

    /// <summary>
    /// Cerrojos por franja de <c>talveg:sid</c>, en vez de uno global: la entrega de una línea (sinks síncronos) solo
    /// detiene a las sesiones de su franja, y una misma sesión cae siempre en la misma. Memoria fija.
    /// </summary>
    public const int Franjas = 64;

    private readonly MemoryCache _ultimas;
    private readonly Lock[] _cerrojos = Enumerable.Range(0, Franjas).Select(_ => new Lock()).ToArray();

    public RegistroDeCambiosDeRolEfectivo(TimeProvider reloj, int capacidad = Capacidad)
    {
        _ultimas = new MemoryCache(new MemoryCacheOptions
        {
            SizeLimit = capacidad,
            Clock = new RelojDeCache(reloj),
        });
    }

    /// <summary>
    /// La franja de cerrojo de una sesión. <see cref="Guid.GetHashCode"/> es determinista (no lleva semilla por
    /// proceso), así que la franja también.
    /// </summary>
    public static int FranjaDe(Guid sid) => (int)((uint)sid.GetHashCode() % Franjas);

    /// <summary>
    /// Si <paramref name="sustitucion"/> es un cambio para la sesión de <paramref name="principal"/>, ejecuta
    /// <paramref name="escribirLinea"/> y la anota como la última registrada; si no, no hace nada. Devuelve si se
    /// escribió. Si <paramref name="escribirLinea"/> lanza, no se anota y la próxima petición lo intenta de nuevo
    /// (un sink que pierde la línea sin lanzar no llega aquí: ver el segundo caso del resumen).
    /// </summary>
    public bool RegistrarSiCambia(ClaimsPrincipal principal, SustitucionDeRolEfectivo sustitucion, Action escribirLinea)
    {
        if (LeerUsuarioId(principal) is not { } usuarioId
            || SignInManagerCuentaDesactivada.LeerSid(principal) is not { } sid)
        {
            escribirLinea();
            return true;
        }

        var sesion = new SesionDeAutenticacion(usuarioId, sid);
        lock (_cerrojos[FranjaDe(sid)])
        {
            if (_ultimas.TryGetValue(sesion, out SustitucionDeRolEfectivo ultima) && ultima == sustitucion)
                return false;

            escribirLinea();
            _ultimas.Set(sesion, sustitucion, new MemoryCacheEntryOptions
            {
                Size = 1,
                AbsoluteExpirationRelativeToNow = Caducidad,
            });
            return true;
        }
    }

    public void Dispose() => _ultimas.Dispose();

    // La misma lectura que hace la selección de contexto (usuario autenticado y NameIdentifier como Guid), escrita
    // aquí para no sumar una mención a un identificador con deuda terminológica (TerminologiaCanonicaTests).
    private static Guid? LeerUsuarioId(ClaimsPrincipal principal) =>
        principal.Identity?.IsAuthenticated == true
        && Guid.TryParse(principal.FindFirst(ClaimTypes.NameIdentifier)?.Value, out var id)
            ? id
            : null;

    private readonly record struct SesionDeAutenticacion(Guid UsuarioId, Guid Sid);

    private sealed class RelojDeCache(TimeProvider reloj) : ISystemClock
    {
        public DateTimeOffset UtcNow => reloj.GetUtcNow();
    }
}
