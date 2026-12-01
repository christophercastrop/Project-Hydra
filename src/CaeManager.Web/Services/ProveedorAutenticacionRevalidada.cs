using CaeManager.Infrastructure.Identity;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace CaeManager.Web.Services;

/// <summary>
/// Repite, desde dentro del circuito de Blazor, la validación de sesión que
/// la cookie solo hace en peticiones HTTP. Un circuito conserva el
/// <c>ClaimsPrincipal</c> del instante en que se conectó hasta que se cierra
/// (sin tope de duración mientras siga conectado), y todo lo que va por
/// SignalR no genera ninguna petición: sin esto, una cuenta desactivada o con
/// el stamp rotado seguía leyendo y escribiendo en su circuito ya abierto
/// (auditoría de seguridad 2026-09-20).
///
/// <para>
/// Cada <see cref="RevalidationInterval"/> abre un ámbito propio y pregunta a
/// <see cref="IVigenciaSesionCuenta"/> —la misma pregunta que hace la cookie, sin cargar la
/// cuenta en una Sesión Privilegiada— si el principal sigue valiendo (sello, cuenta activa e
/// identificador de sesión no revocado: cerrar sesión en otra pestaña o en todos los
/// dispositivos corta también el circuito en el ciclo siguiente). Se pregunta siempre por el
/// principal del circuito, que es el Actor real. Si no, el estado pasa a anónimo: el
/// <c>TenantActual</c> queda sin tenant, el filtro global de EF deniega
/// y <c>CurrentUserService</c> no devuelve usuario, así que las Commands
/// fallan cerradas — el mismo camino que ya sigue cualquier petición sin
/// sesión.
/// </para>
///
/// <para>
/// <b>Un error al validar falla cerrado.</b> Si la base falla (también con un
/// tiempo de espera del proveedor que llegue como cancelación con un token que no
/// es el del ciclo) también al repetir la consulta una vez en el acto, no se
/// puede afirmar que la sesión siga valiendo: se marca
/// invalidada y el circuito pasa a anónimo, con un aviso en el log que solo lleva
/// el tipo de la excepción (su mensaje puede arrastrar datos de la consulta). La
/// cookie no se toca: al recargar, sigue su propia validación por petición. La
/// cancelación del propio ciclo (circuito que se cierra o se desconecta, ciclo
/// nuevo) no invalida nada. El intervalo es el de
/// <see cref="SecurityStampValidatorOptions.ValidationInterval"/>, el mismo de la
/// cookie, configurable con <c>Sesion:IntervaloRevalidacionSegundos</c>.
/// </para>
///
/// <para>
/// <b>Tope de circuitos y Actor real del circuito.</b> El framework instala el
/// principal del circuito por <see cref="IHostEnvironmentAuthenticationStateProvider"/>
/// al nacer (<c>StartCircuit</c>, <c>ResumeCircuit</c>) y al reconectarse
/// (<c>ConnectCircuit</c>). Antes de instalarlo se consulta
/// <see cref="AdmisionDelCircuito"/>: al nacer, el circuito que pasa del tope por
/// usuario se rechaza sin instalar nada. La reconexión con otro Actor real la
/// rechaza antes <see cref="FiltroCircuitosBlazor"/>, sin que el framework traspase el
/// transporte ni envíe los renders pendientes; si aun así llegara aquí, el circuito
/// queda anónimo y con la sesión invalidada en vez de pasar a ese otro usuario. Las
/// llamadas internas del bucle de revalidación no pasan por aquí.
/// </para>
/// </summary>
public sealed class ProveedorAutenticacionRevalidada(
    ILoggerFactory loggerFactory,
    IServiceScopeFactory scopeFactory,
    IOptions<SecurityStampValidatorOptions> opciones,
    TimeProvider? reloj = null,
    ActividadSesiones? actividad = null,
    AdmisionDelCircuito? admision = null)
    : RevalidatingServerAuthenticationStateProvider(loggerFactory), ISesionDeCircuitoInvalidable,
        IHostEnvironmentAuthenticationStateProvider
{
    private readonly ILogger _logger = loggerFactory.CreateLogger<ProveedorAutenticacionRevalidada>();
    private volatile bool _sesionInvalidada;

    public bool SesionInvalidada => _sesionInvalidada;

    void IHostEnvironmentAuthenticationStateProvider.SetAuthenticationState(Task<AuthenticationState> authenticationStateTask)
    {
        // Puede lanzar LimiteCircuitosExcedidoException al nacer el circuito: antes de instalar nada.
        if (admision?.AlFijarPrincipal(authenticationStateTask) == ResultadoAdmision.ActorRealDistinto)
        {
            _sesionInvalidada = true;
            // Segunda línea: FiltroCircuitosBlazor ya rechaza este ConnectCircuit antes de traspasar el transporte.
            // Sin Id de usuario ni de circuito, igual que el resto de avisos de este proveedor.
            _logger.LogWarning("Reconexión de un circuito con otro Actor real; el circuito queda sin sesión.");
            SetAuthenticationState(Task.FromResult(new AuthenticationState(new System.Security.Claims.ClaimsPrincipal(
                new System.Security.Claims.ClaimsIdentity()))));
            return;
        }

        SetAuthenticationState(authenticationStateTask);
    }

    protected override TimeSpan RevalidationInterval => opciones.Value.ValidationInterval;

    protected override async Task<bool> ValidateAuthenticationStateAsync(
        AuthenticationState authenticationState, CancellationToken cancellationToken)
    {
        // Un circuito anónimo (pantalla de acceso) no tiene nada que validar;
        // sin esto, cada ciclo lo «invalidaría» y provocaría un render inútil.
        if (authenticationState.User.Identity?.IsAuthenticated != true)
            return true;

        // Tope de 12 h desde el inicio de sesión (ver CaducidadSesion): un circuito
        // abierto no hace peticiones, así que la cookie no lo cortaría. Sin hora de
        // inicio legible, también falla cerrado. No consulta la base.
        var ahora = (reloj ?? TimeProvider.System).GetUtcNow();
        if (!CaducidadSesion.EsVigente(authenticationState.User, ahora))
        {
            _sesionInvalidada = true;
            return false;
        }

        // Sin identificador de sesión (cookie anterior a la revocación en servidor) no hay
        // nada que revocar: falla cerrado sin consultar la base. Con él, la consulta de abajo
        // comprueba además que la sesión no esté revocada.
        if (SignInManagerCuentaDesactivada.LeerSid(authenticationState.User) is not { } sid)
        {
            _sesionInvalidada = true;
            return false;
        }

        // Inactividad (ver CaducidadSesion): la conexión viva del circuito no cuenta,
        // solo las señales de interacción. Tampoco consulta la base.
        // Se lee una sola vez, junto a la hora del ciclo: una señal que llegara durante las
        // consultas quedaría en el futuro de esa hora y expulsaría a quien acaba de interactuar.
        var ultimaRegistrada = actividad?.Leer(sid);
        if (!CaducidadSesion.SigueActiva(authenticationState.User, ultimaRegistrada, ahora))
        {
            _sesionInvalidada = true;
            return false;
        }

        for (var intento = 1; ; intento++)
        {
            try
            {
                await using var ambito = scopeFactory.CreateAsyncScope();
                var vigencia = ambito.ServiceProvider.GetRequiredService<IVigenciaSesionCuenta>();
                // El principal del circuito no cambia: lo que el Administrador del Tenant haya
                // ajustado desde que se conectó llega en el principal vigente.
                var principalVigente = await vigencia.PrincipalVigenteAsync(authenticationState.User, cancellationToken);
                var vigente = principalVigente is not null
                    && CaducidadSesion.CircuitoAdmitido(
                        authenticationState.User, principalVigente, ultimaRegistrada, ahora);
                if (!vigente) _sesionInvalidada = true;
                return vigente;
            }
            catch (Exception) when (cancellationToken.IsCancellationRequested)
            {
                // Cancelación pedida por el propio bucle base (circuito que se cierra o ciclo
                // nuevo), llegue con la excepción que llegue: el ámbito o la conexión pueden
                // estar ya desechándose. El bucle base (RevalidationLoop) solo toma por cierre
                // normal una TaskCanceledException con SU token; cualquier otra excepción
                // —incluida una OperationCanceledException con el token correcto— cae en
                // ForceSignOut() y deja el estado anónimo aunque acabe de instalarse una
                // autenticación nueva. Por eso no se relanza la excepción original sino una
                // equivalente que el bucle reconoce.
                throw new TaskCanceledException(null, null, cancellationToken);
            }
            catch (Exception) when (intento < IntentosPorCiclo)
            {
                // Un fallo puntual (conexión del pool que murió con un reinicio de la base)
                // se repite una vez en el acto antes de fallar cerrado.
            }
            catch (Exception ex)
            {
                _logger.LogWarning("No se pudo revalidar la sesión del circuito ({TipoError}); se invalida la sesión del circuito.",
                    ex.GetType().Name);
                _sesionInvalidada = true;
                return false;
            }
        }
    }

    /// <summary>Consultas por ciclo antes de dar la sesión por inválida ante un error.</summary>
    private const int IntentosPorCiclo = 2;
}

/// <summary>
/// Un proveedor de autenticación de circuito que sabe si su sesión dejó de
/// valer. Lo consultan <c>TenantActual</c> y <c>CurrentUserService</c> ANTES
/// de caer a <c>IHttpContextAccessor</c>: dentro de un circuito el
/// <c>HttpContext</c> es el de la petición que lo abrió (medido: sigue
/// presente y autenticado, con el usuario de entonces), así que sin esto un
/// circuito ya invalidado recuperaba su identidad por el fallback pensado para
/// los endpoints sin circuito, y seguía sirviendo datos. Ver
/// <see cref="ProveedorAutenticacionRevalidada"/>.
/// </summary>
public interface ISesionDeCircuitoInvalidable
{
    bool SesionInvalidada { get; }
}
