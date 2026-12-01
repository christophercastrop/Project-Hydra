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
/// <b>Por qué el peor caso es una línea de más y nunca una de menos.</b> El estado es solo la última sustitución
/// registrada, en memoria del proceso: sin persistencia, sin migraciones. Todo lo que puede perderlo —un reinicio,
/// otra réplica que no lo comparte, la caducidad deslizante de <see cref="Caducidad"/> sin peticiones, el desalojo
/// por <see cref="Capacidad"/> o una entrada que no cupo— deja la sesión <b>sin</b> registro previo, y una sesión
/// sin registro previo registra. Solo se omite una línea cuando este mismo proceso tiene anotado, para esta misma
/// sesión, exactamente el mismo hecho, y solo se anota un hecho a la vez que se decide registrarlo. Sin
/// <c>talveg:sid</c> legible (la extensión del navegador, una cookie anterior a la marca) no hay sesión que
/// distinguir y se registra siempre, como antes de E-05. La comparación y la anotación van bajo un cerrojo: dos
/// peticiones simultáneas de la misma sesión con hechos distintos se ordenan, y cada una se compara con la anterior
/// en ese orden, así que ninguna alternancia entre dos hechos queda sin su línea.
/// </para>
///
/// <para>
/// <b>Qué no es.</b> No autoriza nada ni cambia la sustitución: el rol del principal se resuelve igual en cada
/// petición. Solo decide si la línea se escribe.
/// </para>
/// </summary>
public sealed class RegistroDeCambiosDeRolEfectivo : IDisposable
{
    /// <summary>Caducidad deslizante: una sesión sin peticiones durante este tiempo vuelve a registrar.</summary>
    public static readonly TimeSpan Caducidad = TimeSpan.FromMinutes(30);

    /// <summary>Sesiones anotadas como mucho; por encima se desalojan y, al volver, registran de nuevo.</summary>
    public const int Capacidad = 10_000;

    private readonly MemoryCache _ultimas;
    private readonly Lock _cerrojo = new();

    public RegistroDeCambiosDeRolEfectivo(TimeProvider reloj, int capacidad = Capacidad)
    {
        _ultimas = new MemoryCache(new MemoryCacheOptions
        {
            SizeLimit = capacidad,
            Clock = new RelojDeCache(reloj),
        });
    }

    /// <summary>
    /// ¿Es <paramref name="sustitucion"/> un cambio para la sesión de <paramref name="principal"/>? Si lo es, queda
    /// anotada como la última registrada: quien llama tiene que escribir la línea.
    /// </summary>
    public bool EsCambio(ClaimsPrincipal principal, SustitucionDeRolEfectivo sustitucion)
    {
        if (ClienteActivoSeleccionado.LeerUsuarioActual(principal) is not { } usuarioId
            || SignInManagerCuentaDesactivada.LeerSid(principal) is not { } sid)
            return true;

        var sesion = new SesionDeAutenticacion(usuarioId, sid);
        lock (_cerrojo)
        {
            if (_ultimas.TryGetValue(sesion, out SustitucionDeRolEfectivo ultima) && ultima == sustitucion)
                return false;

            _ultimas.Set(sesion, sustitucion, new MemoryCacheEntryOptions
            {
                Size = 1,
                SlidingExpiration = Caducidad,
            });
            return true;
        }
    }

    public void Dispose() => _ultimas.Dispose();

    private readonly record struct SesionDeAutenticacion(Guid UsuarioId, Guid Sid);

    private sealed class RelojDeCache(TimeProvider reloj) : ISystemClock
    {
        public DateTimeOffset UtcNow => reloj.GetUtcNow();
    }
}
