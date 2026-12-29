using System.Security.Claims;
using CaeManager.Application.Common;
using CaeManager.Application.Tenants;
using CaeManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Identity;

/// <summary>
/// La identidad con la que un ámbito de servicios sin sesión aplica UNA decisión ya tomada por una persona: la de esa
/// persona, comprobada otra vez al abrirla. Vacía mientras <see cref="AperturaIdentidadParaUnaDecision"/> no la abra. Quién
/// puede abrirla lo fija <c>IdentidadParaUnaDecisionTests</c>, en las pruebas de arquitectura.
/// <para>
/// No concede nada: es el usuario, su Tenant de origen y su rol de hoy. Capacidad, cartera, D-12 y RLS las sigue decidiendo
/// cada comando y la base, igual que con una sesión. Solo vale dentro del <see cref="AmbitoTenantExplicito"/> de ese mismo
/// Tenant; fuera de él no hay usuario.
/// </para>
/// <para>
/// Vive en el ámbito de servicios y no en un <c>AsyncLocal</c>: muere con él y no puede llegar a la decisión siguiente. Dentro
/// del ámbito vale para cualquier comando: quien la abra envía solo el de su decisión, y uno que aplique varias no sirve.
/// </para>
/// <para>
/// Con ella abierta, la base recibe el contexto de una petición de ese usuario, no el de un trabajo de fondo: las funciones
/// reservadas a los trabajos de fondo la rechazan.
/// </para>
/// </summary>
public sealed class IdentidadParaUnaDecision
{
    private ClaimsPrincipal? _principal;
    private Guid _tenantId;

    /// <summary>Ya se pidió en este ámbito, se concediera o no. No hay segunda vez.</summary>
    public bool Pedida { get; private set; }

    /// <summary>La identidad abierta, o <c>null</c> si no se concedió o el Tenant del ámbito ya no es el suyo.</summary>
    public ClaimsPrincipal? Principal => AmbitoTenantExplicito.TenantIdActual == _tenantId ? _principal : null;

    internal void Pedir()
    {
        if (Pedida)
            throw new InvalidOperationException("Cada decisión necesita su propio ámbito de servicios.");
        Pedida = true;
    }

    internal void Conceder(ClaimsPrincipal principal, Guid tenantId) => (_principal, _tenantId) = (principal, tenantId);
}

/// <summary>
/// Abre <see cref="IdentidadParaUnaDecision"/> para el autor de una decisión. Está aparte porque lee la base, y quien resuelve
/// la identidad en cada comando de la conexión no puede depender de ella.
/// </summary>
public sealed class AperturaIdentidadParaUnaDecision(
    IdentidadParaUnaDecision identidad,
    ICurrentUserService usuarioActual,
    CaeManagerDbContext db,
    IUserClaimsPrincipalFactory<ApplicationUser> fabrica,
    IEstadoOperativoTenant estadoOperativo,
    IHttpContextAccessor peticion,
    TimeProvider reloj)
{
    /// <summary>
    /// Falso, y el ámbito se queda sin usuario, si la decisión no guarda el sello de la sesión que la tomó o ya no es el de
    /// la cuenta (<paramref name="huellaSelloAlDecidir"/>, leído en la misma consulta que la cuenta), si la cuenta no es del Tenant del ámbito, está desactivada, tiene pendiente la
    /// contraseña o el segundo factor que se le exige, no tiene un único rol, o su Tenant está suspendido. Son las condiciones
    /// de una sesión que se pueden comprobar sin sesión; el rol es el guardado hoy, no el que tenía al decidir.
    /// La limitación por inicio de sesión local (<see cref="RestriccionLoginLocalClaimsTransformation"/>) es de la sesión y ya
    /// se aplicó al decidir: con ella no se puede decidir. Un bloqueo temporal por contraseñas fallidas no la impide, como
    /// tampoco corta una sesión abierta (<see cref="ApplicationUser.EstaDesactivada"/>).
    /// <para>
    /// Las comprobaciones de aquí no reconocen todos los ámbitos con sesión: un ámbito hijo creado desde un circuito no ve a
    /// su usuario. Por eso los llamadores están contados en las pruebas de arquitectura.
    /// </para>
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// Sin <see cref="AmbitoTenantExplicito"/>, dentro de una petición (también anónima), con un usuario ya resuelto, con
    /// una transacción empezada (la base seguiría sin usuario hasta que acabara), o por segunda vez en el mismo ámbito de
    /// servicios.
    /// </exception>
    public async Task<bool> AbrirAsync(Guid autorId, string? huellaSelloAlDecidir, CancellationToken ct)
    {
        if (AmbitoTenantExplicito.TenantIdActual is not { } tenantId)
            throw new InvalidOperationException("La identidad para una decisión necesita el Tenant de esa decisión.");
        if (peticion.HttpContext is not null || await usuarioActual.ObtenerUsuarioActualIdAsync() is not null)
            throw new InvalidOperationException("Una petición o un ámbito con usuario tiene su propia identidad: no se sustituye.");
        if (db.Database.CurrentTransaction is not null)
            throw new InvalidOperationException("La identidad para una decisión se abre antes que la transacción que la aplica.");
        identidad.Pedir();

        var cuenta = await db.Users.AsNoTracking()
            .SingleOrDefaultAsync(u => u.Id == autorId && u.TenantId == tenantId, ct);
        if (cuenta is null || cuenta.EstaDesactivada(reloj.GetUtcNow())
            || huellaSelloAlDecidir is null || cuenta.SecurityStamp is not { Length: > 0 } sello
            || HuellaSelloSeguridad.De(sello) != huellaSelloAlDecidir
            || await estadoOperativo.EstaSuspendidoAsync(tenantId, ct))
            return false;

        // Los mismos claims que al iniciar sesión: así el rol y la activación pendiente tienen una sola definición.
        var principal = await fabrica.CreateAsync(cuenta);
        if (principal.HasClaim(c => c.Type == TenantClaimsPrincipalFactory.TipoClaimRequiereActivacion)
            || principal.FindAll(ClaimTypes.Role).Count() != 1)
            return false;

        identidad.Conceder(principal, tenantId);
        return true;
    }
}
