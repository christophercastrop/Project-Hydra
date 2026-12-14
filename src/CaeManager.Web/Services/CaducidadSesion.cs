using System.Globalization;
using System.Security.Claims;
using CaeManager.Domain.Configuracion;
using CaeManager.Infrastructure.Autenticacion;
using CaeManager.Infrastructure.Identity;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;

namespace CaeManager.Web.Services;

/// <summary>
/// Caducidad de la sesión de la cookie de aplicación (decisiones de 2026-10-28 y
/// 2026-10-31; ASVS 4.0.3 V3.3.2, V3.4.1): el plazo de inactividad del Tenant
/// propietario de la cuenta, 30 minutos sin interacción si no lo cambió, y como máximo 12 horas desde el inicio de sesión aunque haya actividad, y cookie
/// no persistente, que termina al cerrar el navegador.
///
/// <para>
/// <b>No persistente.</b> <see cref="Configurar"/> fuerza
/// <see cref="AuthenticationProperties.IsPersistent"/> a <c>false</c> en toda emisión,
/// sea cual sea el camino que la pida. La cookie no lleva <c>Expires</c>; la caducidad
/// real la deciden las marcas de abajo, dentro del ticket.
/// </para>
///
/// <para>
/// <b>Hora de inicio.</b> La primera emisión de la sesión (contraseña, segundo
/// factor, callback de Microsoft) la guarda en
/// <see cref="AuthenticationProperties.Items"/> y como claim del principal, ambos
/// dentro del ticket cifrado. Una reemisión que conserva las propiedades del
/// ticket —el refresco deslizante del manejador de cookies, el del
/// <c>SecurityStampValidator</c> y <c>RefreshSignInAsync</c> al cambiar la
/// contraseña o activar el segundo factor— conserva la hora original: deslizar
/// no reinicia el tope.
/// </para>
///
/// <para>
/// <b>Inactividad.</b> Conexión abierta no es actividad: ni el circuito de SignalR, ni
/// sus pings, ni una reconexión, ni el refresco deslizante cuentan. Solo cuenta la señal
/// <see cref="RutaSenalInteraccion"/>, que <c>wwwroot/js/actividad-sesion.js</c> envía
/// cuando la persona hace clic, escribe o envía un formulario, como mucho una vez por
/// minuto. Tras revalidar guarda la marca en una cookie protegida aparte, ligada al
/// identificador de sesión, y en <see cref="ActividadSesiones"/> para los circuitos
/// abiertos. Una señal nunca escribe ni borra la cookie de aplicación, aunque coincida
/// con un formulario que cambie el sello. La siguiente petición incorpora la marca
/// al ticket. No se persiste en la base, y no es un registro de jornada.
/// Un relevo de ranuras deja los circuitos viejos sin ver las señales nuevas: pueden
/// caer antes de plazo. Al recargar se recupera la actividad salvo si se vuelve a la
/// versión anterior, que ignora la cookie de actividad y puede pedir un nuevo inicio
/// de sesión a quien solo interactuó en el circuito durante el plazo de inactividad.
/// El cliente puede mentir con su propia cookie, pero eso no alarga el tope de 12 h;
/// el plazo protege un puesto desatendido, no frente a quien ya tiene la sesión.
/// </para>
///
/// <para>
/// <b>Plazo del Tenant.</b> Viaja en el ticket
/// (<see cref="TenantClaimsPrincipalFactory.TipoClaimMinutosInactividad"/>), así que la
/// cookie toma un cambio en la siguiente revalidación del sello. El circuito lo lee en su
/// ciclo (<see cref="CircuitoAdmitido"/>) y aplica el más corto entre ese y el que tenía al
/// conectarse: un plazo ampliado le llega al recargar. Sin claim legible y en rango, vale
/// <see cref="Inactividad"/>: nunca un plazo mayor por un dato que no se entiende.
/// </para>
///
/// <para>
/// <b>Fallo cerrado.</b> La cookie sin hora de inicio legible o con más de 12 horas se
/// rechaza, y también la que supera el plazo de inactividad o trae una marca
/// ilegible. Salvo en la señal se borra además del navegador. Si falta la marca de
/// interacción, se le pone en sus primeras peticiones, en vez de cerrar sesiones activas,
/// cuenta desde la primera vez que se ve y queda guardada en la siguiente revalidación
/// del sello. El circuito de Blazor no hace peticiones
/// HTTP: <see cref="ProveedorAutenticacionRevalidada"/> mira el tope y la inactividad en
/// cada ciclo de revalidación y pasa a anónimo sin consultar la base.
/// </para>
///
/// <para>
/// <b>Identificador de sesión.</b> La cookie sin identificador de sesión
/// (<c>SignInManagerCuentaDesactivada.ClaimSid</c>), es decir, la emitida antes
/// de la revocación en servidor, también se rechaza aquí, en la primera
/// petición. Que el identificador siga vivo en la base lo comprueba la revalidación
/// del sello (<c>SignInManagerCuentaDesactivada.ValidateSecurityStampAsync</c>),
/// cada 60 s, para la cookie y para el circuito por igual.
/// </para>
///
/// <para>
/// <b>Token de la extensión (issue #1891).</b> Lleva la hora de inicio y la última interacción
/// de la sesión de la que salió (<see cref="MarcasParaExtension"/>), y vale mientras esa sesión
/// valdría con estas mismas reglas (<see cref="SesionOrigenVigente"/>, que aplica
/// <see cref="SesionOrigenExtension"/>): tope desde el inicio y plazo del Tenant propietario de la
/// cuenta, el menor entre el que regía al emitir, que va en el token, y el vigente, con la
/// interacción más reciente entre la del token y la anotada en <see cref="ActividadSesiones"/>.
/// Usar la extensión no cuenta como interacción. Por eso vencer por inactividad no revoca el
/// identificador de sesión: sin una señal de la interfaz web, que la cookie ya caducada no
/// admite, ninguna marca avanza, tampoco tras un reinicio, que solo vacía la memoria, y ampliar
/// el plazo del Tenant no alarga el del token. El caso de acortar el plazo por debajo del que regía
/// al emitir, vencer y volver a ampliarlo lo cierra para el token la generación de la política de la
/// extensión (#2294, decisión del 2026-11-16): acortar el plazo la sube, y todo token emitido antes
/// queda vencido para siempre (<c>ParametroSistema.GeneracionPoliticaExtension</c>), y el que se emite
/// después lleva el menor entre el plazo del principal y el de la base, para no nacer con el plazo de
/// antes del acortamiento (<c>EmisorTokenExtension</c>). La copia de la
/// cookie, que toma el plazo vigente en su revalidación, conserva ese caso: no guarda que su sesión
/// venció, y cerrarlo para la cookie queda fuera de este cambio.
/// </para>
///
/// <para>
/// <b>Cookie Secure.</b> Siempre, salvo en Development: el arnés E2E de CI sirve
/// por http://127.0.0.1 en Development, y una cookie Secure no viaja por http.
/// </para>
/// </summary>
public static class CaducidadSesion
{
    /// <summary>Clave en las propiedades del ticket y tipo del claim con la hora de inicio (segundos Unix).</summary>
    public const string MarcaInicio = "talveg:inicio-sesion";

    /// <summary>Clave en las propiedades del ticket y tipo del claim con la última interacción (segundos Unix).</summary>
    public const string MarcaInteraccion = "talveg:ultima-interaccion";

    /// <summary>POST sin cuerpo que envía <c>actividad-sesion.js</c> cuando la persona interactúa.</summary>
    public const string RutaSenalInteraccion = "/sesion/actividad";

    /// <summary>El plazo cuando el ticket no trae uno válido del Tenant: ver <see cref="PlazoInactividad"/>.</summary>
    public static readonly TimeSpan Inactividad = TimeSpan.FromMinutes(ParametroSistema.MinutosInactividadSesionPorDefecto);
    public static readonly TimeSpan DuracionMaxima = TimeSpan.FromHours(12);

    /// <summary>
    /// Vida de la cookie en el manejador: solo es una cota exterior. El plazo efectivo
    /// es el de <see cref="PlazoInactividad"/>.
    /// </summary>
    public static readonly TimeSpan VidaCookie = TimeSpan.FromHours(8);

    public static void ConfigurarHsts(IServiceCollection servicios) =>
        servicios.AddHsts(opciones => opciones.MaxAge = TimeSpan.FromDays(365));

    // SecurityStampValidator también cierra los esquemas auxiliares al rechazar el sello.
    public static void ProtegerCookiesAuxiliares(IServiceCollection servicios)
    {
        foreach (var esquema in new[] { IdentityConstants.ExternalScheme, IdentityConstants.TwoFactorUserIdScheme,
                     IdentityConstants.TwoFactorRememberMeScheme })
            servicios.Configure<CookieAuthenticationOptions>(esquema, opciones =>
                opciones.CookieManager = new CookieActividadSesion(opciones, aplicacion: false));
    }

    public static void Configurar(CookieAuthenticationOptions opciones, IHostEnvironment entorno)
    {
        opciones.ExpireTimeSpan = VidaCookie;
        opciones.SlidingExpiration = true;
        opciones.Cookie.SecurePolicy = entorno.IsDevelopment() ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
        opciones.Cookie.HttpOnly = true;
        if (opciones.Cookie.SameSite == SameSiteMode.None)
            opciones.Cookie.SameSite = SameSiteMode.Lax;

        opciones.CookieManager = new CookieActividadSesion(opciones);
        var deslizarOriginal = opciones.Events.OnCheckSlidingExpiration;
        opciones.Events.OnCheckSlidingExpiration = async contexto =>
        {
            await deslizarOriginal(contexto);
            // El manejador decide esto antes de validar. Si hizo falta la marca para leer
            // el ticket, solo una revalidación efectiva del sello puede pedir su renovación.
            if (EsPostDeActividad(contexto.Request) || LecturaConActividad(contexto.Properties))
                contexto.ShouldRenew = false;
        };

        var salirOriginal = opciones.Events.OnSigningOut;
        opciones.Events.OnSigningOut = async contexto =>
        {
            await salirOriginal(contexto);
            CookieActividadSesion.BorrarAlSalir(contexto);
        };

        var firmarOriginal = opciones.Events.OnSigningIn;
        opciones.Events.OnSigningIn = async contexto =>
        {
            contexto.Properties.IsPersistent = false;

            // Solo una emisión con propiedades nuevas fija las horas; una que trae las
            // del ticket vigente (aunque ya no valga) las conserva tal cual.
            var ahora = Sello(Reloj(contexto.HttpContext).GetUtcNow());
            if (!contexto.Properties.Items.TryGetValue(MarcaInicio, out var inicio) || inicio is null)
            {
                inicio = ahora;
                contexto.Properties.Items[MarcaInicio] = inicio;
            }
            if (!contexto.Properties.Items.TryGetValue(MarcaInteraccion, out var interaccion) || interaccion is null)
            {
                interaccion = ahora;
                contexto.Properties.Items[MarcaInteraccion] = interaccion;
            }
            PonerMarca(contexto.Principal, MarcaInicio, inicio);
            PonerMarca(contexto.Principal, MarcaInteraccion, interaccion);
            await firmarOriginal(contexto);
        };

        // Envuelve al SecurityStampValidator (y a OmitirRevalidacionDeStampEnRuta):
        // el tope se mira antes de consultar la base, también en /Error.
        var validarOriginal = opciones.Events.OnValidatePrincipal;
        opciones.Events.OnValidatePrincipal = async contexto =>
        {
            var ahora = Reloj(contexto.HttpContext).GetUtcNow();
            var propiedades = contexto.Properties.Items;
            var actividad = contexto.HttpContext.RequestServices.GetService<ActividadSesiones>();
            var sid = CaeManager.Infrastructure.Identity.SignInManagerCuentaDesactivada.LeerSid(contexto.Principal);
            var ultimaRegistrada = sid is { } sesion ? actividad?.Leer(sesion) : null;
            var sinMarcaInteraccion = !propiedades.TryGetValue(MarcaInteraccion, out var interaccion) || interaccion is null;
            var plazo = PlazoInactividad(contexto.Principal);
            var anotada = CookieActividadSesion.Leer(contexto, sid, ref plazo);
            if (anotada is not null && (ultimaRegistrada is null || anotada > ultimaRegistrada))
                ultimaRegistrada = anotada;
            if (!propiedades.TryGetValue(MarcaInicio, out var inicio)
                || inicio is null
                || !EsVigente(inicio, ahora)
                // La cookie emitida antes de los identificadores de sesión no se puede revocar:
                // se rechaza en la primera petición, sin esperar a la revalidación del sello.
                || sid is null
                || !(sinMarcaInteraccion
                    ? ultimaRegistrada is null || SigueActiva(ultimaRegistrada, ahora, plazo)
                    : SigueActiva(Leer(interaccion), ultimaRegistrada, ahora, plazo)))
            {
                contexto.RejectPrincipal();
                await contexto.HttpContext.SignOutAsync(contexto.Scheme.Name);
                return;
            }

            // Una cookie emitida antes de este cambio puede ser persistente: deja de serlo en
            // su siguiente reemisión.
            contexto.Properties.IsPersistent = false;
            if (sinMarcaInteraccion)
            {
                // Se cuenta desde la primera vez que se ve: si no, una copia de la cookie sin
                // marca renovaría el plazo en cada petición, hasta el tope de 12 h.
                interaccion = Sello(ultimaRegistrada ?? ahora);
                propiedades[MarcaInteraccion] = interaccion;
            }

            // Después de comprobar el plazo: una señal tardía no revive una sesión ya caducada.
            var conInteraccion = EsSenalInteraccion(contexto.Request);
            if (conInteraccion)
            {
                // Sin IssuedUtc, Identity comprueba ahora el sello, la cuenta y la sesión
                // en la base, incluso si acaba de emitir el ticket.
                var emitida = contexto.Properties.IssuedUtc;
                contexto.Properties.IssuedUtc = null;
                await validarOriginal(contexto);
                contexto.Properties.IssuedUtc = emitida;
                contexto.ShouldRenew = false;
            }
            else
            {
                await validarOriginal(contexto);
            }

            if (contexto.Principal is null)
                return;

            // La revalidación pudo traer un plazo más corto del Tenant: rige ya, antes de que
            // esta señal renueve una sesión que con él había caducado.
            if (!SigueActiva(Leer(interaccion), ultimaRegistrada, ahora, PlazoInactividad(contexto.Principal)))
            {
                contexto.RejectPrincipal();
                await contexto.HttpContext.SignOutAsync(contexto.Scheme.Name);
                return;
            }

            if (contexto.ShouldRenew && LecturaConActividad(contexto.Properties))
            {
                // La renovación autorizada por Identity vuelve a durar ocho horas.
                contexto.Properties.IssuedUtc = ahora;
                contexto.Properties.ExpiresUtc = ahora + VidaCookie;
            }

            if (conInteraccion)
            {
                interaccion = Sello(ahora);
                CookieActividadSesion.Anotar(contexto, sid.Value, Leer(inicio)!.Value, ahora, PlazoInactividad(contexto.Principal));
            }
            else if (ultimaRegistrada is { } ultima && ultima > Leer(interaccion))
                interaccion = Sello(ultima);
            if (conInteraccion || (sinMarcaInteraccion && ultimaRegistrada is null))
                actividad?.Anotar(sid.Value, ahora);
            propiedades[MarcaInteraccion] = interaccion;

            // El SecurityStampValidator reemplaza el principal por uno recién
            // construido desde la base, sin las marcas: se le vuelven a poner.
            PonerMarca(contexto.Principal, MarcaInicio, inicio);
            PonerMarca(contexto.Principal, MarcaInteraccion, interaccion!);
        };
    }

    /// <summary>El principal lleva una hora de inicio legible y de hace menos de <see cref="DuracionMaxima"/>.</summary>
    public static bool EsVigente(ClaimsPrincipal principal, DateTimeOffset ahora) =>
        EsVigente(principal.FindFirst(MarcaInicio)?.Value, ahora);

    /// <summary>
    /// El plazo de inactividad del principal. Un claim ausente, ilegible o fuera de rango vale
    /// <see cref="Inactividad"/>.
    /// </summary>
    public static TimeSpan PlazoInactividad(ClaimsPrincipal? principal) =>
        int.TryParse(principal?.FindFirst(TenantClaimsPrincipalFactory.TipoClaimMinutosInactividad)?.Value,
                NumberStyles.None, CultureInfo.InvariantCulture, out var minutos)
        && ParametroSistema.MinutosInactividadSesionValidos(minutos)
            ? TimeSpan.FromMinutes(minutos)
            : Inactividad;

    /// <summary>
    /// ¿Hubo una interacción dentro del <see cref="PlazoInactividad"/>? Vale la más reciente
    /// entre la del principal y <paramref name="ultimaRegistrada"/>, porque el principal de
    /// un circuito se queda como estaba al conectarse. Sin marca de interacción cuenta el
    /// inicio de sesión, nunca el momento actual.
    /// </summary>
    public static bool SigueActiva(ClaimsPrincipal principal, DateTimeOffset? ultimaRegistrada, DateTimeOffset ahora) =>
        SigueActiva(principal, ultimaRegistrada, ahora, PlazoInactividad(principal));

    /// <summary>
    /// Las marcas que se guardan en el token de la extensión (issue #1891): la hora de inicio y la
    /// interacción más reciente entre la del principal y <paramref name="ultimaRegistrada"/>. Sin marca
    /// de interacción cuenta el inicio. <c>null</c> si la sesión ya no está vigente: sin inicio legible,
    /// pasada de <see cref="DuracionMaxima"/> o caducada con el <see cref="PlazoInactividad"/> del principal.
    /// </summary>
    public static MarcasSesionOrigen? MarcasParaExtension(ClaimsPrincipal principal, DateTimeOffset? ultimaRegistrada, DateTimeOffset ahora)
    {
        if (Leer(principal.FindFirst(MarcaInicio)?.Value) is not { } inicio || !EsVigente(inicio, ahora))
            return null;

        var marca = Leer(principal.FindFirst(MarcaInteraccion)?.Value) ?? inicio;
        var ultima = marca < ultimaRegistrada ? ultimaRegistrada.Value : marca;
        var plazo = PlazoInactividad(principal);
        return SigueActiva(ultima, ahora, plazo) ? new MarcasSesionOrigen(inicio, ultima, plazo) : null;
    }

    /// <summary>
    /// ¿Sigue vigente la sesión de origen de un token de extensión? Las mismas reglas que la cookie:
    /// menos de <see cref="DuracionMaxima"/> desde el inicio y una interacción, la del token o
    /// <paramref name="ultimaRegistrada"/> si es posterior, dentro del menor entre el plazo que regía al
    /// emitir (<see cref="MarcasSesionOrigen.PlazoInactividad"/>) y el <see cref="PlazoInactividad"/> de
    /// <paramref name="cuenta"/>: acortarlo rige ya y ampliarlo no revive un token vencido. El uso del
    /// token no cuenta como interacción: nadie anota nada por él.
    /// </summary>
    public static bool SesionOrigenVigente(
        ClaimsPrincipal cuenta, MarcasSesionOrigen marcas, DateTimeOffset? ultimaRegistrada, DateTimeOffset ahora)
    {
        var vigente = PlazoInactividad(cuenta);
        var plazo = marcas.PlazoInactividad < vigente ? marcas.PlazoInactividad : vigente;
        return EsVigente(marcas.Inicio, ahora)
            && SigueActiva(marcas.UltimaInteraccion < ultimaRegistrada ? ultimaRegistrada : marcas.UltimaInteraccion, ahora, plazo);
    }

    /// <summary>
    /// ¿Admite el ajuste vigente del Tenant, recién leído de la base en <paramref name="vigente"/>,
    /// un circuito que sigue con el principal de cuando se conectó? No, si con el plazo vigente la
    /// sesión ya caducó o si la cuenta tiene ahora una activación que antes no tenía: esa solo se
    /// resuelve en una petición HTTP, que es donde actúa el middleware.
    /// </summary>
    public static bool CircuitoAdmitido(
        ClaimsPrincipal circuito, ClaimsPrincipal vigente, DateTimeOffset? ultimaRegistrada, DateTimeOffset ahora) =>
        SigueActiva(circuito, ultimaRegistrada, ahora, PlazoInactividad(vigente))
        && (circuito.HasClaim(c => c.Type == TenantClaimsPrincipalFactory.TipoClaimRequiereActivacion)
            || !vigente.HasClaim(c => c.Type == TenantClaimsPrincipalFactory.TipoClaimRequiereActivacion));

    private static bool SigueActiva(ClaimsPrincipal principal, DateTimeOffset? ultimaRegistrada, DateTimeOffset ahora, TimeSpan plazo)
    {
        var marca = Leer(principal.FindFirst(MarcaInteraccion)?.Value) ?? Leer(principal.FindFirst(MarcaInicio)?.Value);
        return SigueActiva(marca is null || marca < ultimaRegistrada ? ultimaRegistrada : marca, ahora, plazo);
    }

    /// <summary>
    /// Para la cookie: si dos respuestas se cruzan, gana el último <c>Set-Cookie</c> y la marca
    /// puede retroceder, así que también vale lo anotado. Una marca ilegible no vale nunca.
    /// </summary>
    private static bool SigueActiva(DateTimeOffset? marca, DateTimeOffset? ultimaRegistrada, DateTimeOffset ahora, TimeSpan plazo) =>
        marca is { } legible && SigueActiva(legible < ultimaRegistrada ? ultimaRegistrada : legible, ahora, plazo);

    private static bool SigueActiva(DateTimeOffset? ultima, DateTimeOffset ahora, TimeSpan plazo) =>
        ultima is { } momento && momento <= ahora && ahora - momento < plazo;

    private static bool LecturaConActividad(AuthenticationProperties propiedades) =>
        propiedades.ExpiresUtc - propiedades.IssuedUtc > VidaCookie;

    internal static bool EsPostDeActividad(HttpRequest peticion) =>
        HttpMethods.IsPost(peticion.Method)
        && peticion.Path.Equals(RutaSenalInteraccion, StringComparison.OrdinalIgnoreCase);

    // Sec-Fetch-Site: SameSite=Lax deja pasar un POST desde otro subdominio del mismo sitio, y
    // una página así no debe poder mantener viva una sesión. Sin la cabecera, no cuenta.
    private static bool EsSenalInteraccion(HttpRequest peticion) =>
        EsPostDeActividad(peticion) && peticion.Headers["Sec-Fetch-Site"] == "same-origin";

    private static bool EsVigente(string? marca, DateTimeOffset ahora) =>
        Leer(marca) is { } inicio && EsVigente(inicio, ahora);

    private static bool EsVigente(DateTimeOffset inicio, DateTimeOffset ahora) =>
        inicio <= ahora && ahora - inicio < DuracionMaxima;

    private static DateTimeOffset? Leer(string? marca) =>
        long.TryParse(marca, NumberStyles.None, CultureInfo.InvariantCulture, out var segundos)
        && segundos <= DateTimeOffset.MaxValue.ToUnixTimeSeconds()
            ? DateTimeOffset.FromUnixTimeSeconds(segundos)
            : null;

    private static string Sello(DateTimeOffset momento) =>
        momento.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);

    private static TimeProvider Reloj(HttpContext contexto) =>
        contexto.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;

    private static void PonerMarca(ClaimsPrincipal? principal, string tipo, string valor)
    {
        if (principal?.Identity is not ClaimsIdentity identidad) return;
        foreach (var claim in identidad.FindAll(tipo).ToArray()) identidad.RemoveClaim(claim);
        identidad.AddClaim(new Claim(tipo, valor));
    }
}
