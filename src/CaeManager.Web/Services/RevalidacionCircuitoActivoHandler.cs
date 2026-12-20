using CaeManager.Application.Common;
using CaeManager.Application.Operaciones;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tenants;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server.Circuits;
using Microsoft.Extensions.Options;

namespace CaeManager.Web.Services;

/// <summary>
/// Repite periódicamente, desde dentro del propio circuito de Blazor Server,
/// la comprobación que <see cref="RevalidacionClienteActivoMiddleware"/> solo
/// podía hacer en peticiones HTTP — un circuito ya abierto que interactúa
/// puramente por SignalR no genera ninguna, así que una delegación revocada
/// mientras el usuario seguía con el workspace abierto no se notaba hasta la
/// siguiente navegación (hallazgo del Módulo 9, auditoría 2026-08-30). La
/// escritura ya estaba cerrada al instante por
/// <c>AutorizacionEscrituraBehavior</c>; lo que quedaba abierto era la
/// lectura dentro de ese circuito ya vivo.
///
/// Registrado como <b>Scoped</b>, no Singleton (a diferencia de
/// <see cref="MetricasCircuitHandler"/>): en Blazor Server el scope de DI
/// scoped es el del circuito, así que esto crea una instancia por circuito
/// con acceso directo a sus servicios scoped — exactamente el mismo patrón
/// que <see cref="CurrentUserService.ObtenerUsuarioAsync"/> ya documenta
/// para <c>AuthenticationStateProvider</c>: dentro de un circuito funciona
/// sin necesitar un <c>HttpContext</c> activo, que es justo lo que no existe
/// mientras el temporizador de fondo corre entre peticiones.
///
/// Muta estado en memoria (<see cref="ClienteActivoSeleccionado.Invalidar"/>) y
/// se lo dice a <see cref="CoordinadorDeRelectura"/> — nunca navega ni cierra el
/// circuito desde aquí: <c>NavigationManager</c> y cualquier operación que
/// dispare un render tienen afinidad con el renderer del circuito, y llamarlas
/// desde un temporizador en segundo plano arriesgaría una excepción de hilo.
/// Quien oculta la página es <c>AccesoRetirado</c>, en su despachador: con una
/// denegación comprobada la vuelve a pedir entera; si la selección no se ha
/// podido comprobar, la deja bloqueada hasta que la persona la actualice.
/// Una petición que llegue antes de ese bloqueo
/// ya despacha su Query con la selección invalidada: el Tenant
/// propietario retirado deja de resolverse y <c>TenantActual</c> cae al Tenant
/// de origen del usuario, igual que el resto de
/// <see cref="ClienteActivoSeleccionado"/>. Un Command, en cambio, ya no cae al
/// Tenant de origen: la pantalla pintó con el Tenant retirado, así que
/// <c>GuardaPestanaObsoletaBehavior</c> lo rechaza y lo deja auditado hasta que
/// la pestaña recarga (D-6 b, R-2; antes se ejecutaba en el Tenant de origen
/// sin que la persona lo supiera). El rol cae con él: el principal del
/// circuito conserva el claim de rol de la cartera retirada, pero
/// <c>CurrentUserService.ObtenerRolEfectivoAsync</c> devuelve sin selección el
/// rol de la sesión en origen, no ese claim (hallazgo del 2026-10-09). Las
/// puertas que preguntan al principal directamente (<c>[Authorize(Roles = …)]</c>,
/// <c>IsInRole</c>) NO pasan por ese método y siguen viendo el rol de la
/// cartera hasta que el circuito se renegocia: las escrituras y el alcance de
/// datos ya no dependen de ellas, y lo que esas puertas dejan pintar queda
/// oculto por el bloqueo de la página.
///
/// Segunda razón de ser, añadida tras el hallazgo de Módulo 1 (CI, 1 de 3 en
/// <c>SeleccionSobreviveAlCircuitoTests</c>): <c>OnCircuitOpenedAsync</c>
/// también fuerza la primera lectura de la selección — ver
/// <see cref="SembrarSeleccionMientrasHayHttpContext"/> — para que memoice
/// con el <c>HttpContext</c> de la negociación del circuito todavía
/// ambiental, en vez de dejar que la memoice quien primero la necesite
/// durante el renderizado, sin esa garantía.
///
/// Tercera, con el Encargo de administración (decisión D-8, 2026-10-08): el
/// claim de rol del circuito queda congelado al negociarlo, y con él el claim
/// <see cref="RolEfectivoDelWorkspaceMiddleware.TipoClaimEncargoAdministracion"/>.
/// Los handlers recalculan el rol en cada llamada, así que Application baja el
/// techo en cuanto el encargo se retira; lo que seguiría abierto son las
/// puertas de página (<c>[Authorize(Roles = …)]</c>, <c>AuthorizeView</c>) del
/// circuito ya vivo. Si el circuito lleva ese claim y el encargo ya no eleva
/// —se retiró, caducó, o la cuenta perdió su perfil en origen—, se invalida la
/// selección, el mismo tratamiento que una cartera revocada: al volver a entrar
/// lo hace con el rol de cartera. El principal del circuito se lee de
/// <see cref="AuthenticationStateProvider"/>, igual que <see cref="CurrentUserService"/>.
///
/// Cuarta, con la Sesión Privilegiada (Z2-1, revisión extensa 2026-10-23): el
/// circuito de Soporte TALVEG que la abrió sigue leyendo el Tenant objetivo
/// mientras viva. Cada tick la revalida contra la base
/// (<c>ISesionPrivilegiadaActual.RevalidarAsync</c>, nunca la memo del circuito)
/// y retira la selección si caducó (DEC-43, 4 h como máximo), si su concesión
/// se revocó o si se cerró desde otra pestaña: el corte llega como tarde en el
/// tick siguiente.
///
/// Un error al revalidar falla cerrado, igual que en
/// <see cref="ProveedorAutenticacionRevalidada"/>: si la comprobación lanza (también
/// con un tiempo de espera del proveedor que llegue como cancelación con un token
/// que no es el del circuito) y vuelve a lanzar al repetirla una sola vez en el
/// acto, no se puede afirmar que el Workspace operativo derivado siga autorizado y
/// se invalida la selección, con un aviso en el log que solo lleva el tipo de la
/// excepción; la página se oculta, pero no se recarga sola (<see cref="EstadoDeLaSeleccion.SinComprobar"/>). Un «no» de la comprobación no se repite. Dentro de la comprobación,
/// solo el cierre del circuito (su token cancelado o la
/// <see cref="PuertaAccesoDatos"/> cerrada) termina el ciclo sin invalidar nada.
/// </summary>
public class RevalidacionCircuitoActivoHandler(
    IClienteActivoSeleccionado clienteActivoSeleccionado,
    ICurrentUserService currentUserService,
    IEncargoDeAdministracionActual encargoDeAdministracionActual,
    AuthenticationStateProvider authenticationStateProvider,
    ITenantsQueryContext dbContext,
    IOperacionesQueryContext operacionesContext,
    ISesionPrivilegiadaActual sesionPrivilegiadaActual,
    PuertaAccesoDatos puertaAccesoDatos,
    IOptions<IntervalosRevalidacionOptions> intervalos,
    ILogger<RevalidacionCircuitoActivoHandler> logger,
    TimeProvider? reloj = null,
    RegistroSeleccionVigente? registroSeleccionVigente = null,
    CoordinadorDeRelectura? coordinadorDeRelectura = null) : CircuitHandler, IAsyncDisposable
{
    /// <summary>
    /// Intervalo por defecto de la revalidación del circuito (invariante I3 del contrato del
    /// selector de Tenant beneficiario): junto con la caducidad de la memoización del alcance
    /// (<c>CaducidadAlcanceOptions</c>, 60 s) acota a esa cota la ventana de lectura tras caducar
    /// una Asignación de Cartera. Fijado en test: subirlo alarga la ventana.
    /// </summary>
    public const int IntervaloPorDefectoSegundos = 60;

    /// <summary>Comprobaciones por ciclo antes de dar la selección por no autorizada ante un error.</summary>
    internal const int IntentosPorCiclo = 2;

    private CancellationTokenSource? _cts;
    private Task? _bucle;

    public override Task OnCircuitOpenedAsync(Circuit circuit, CancellationToken cancellationToken)
    {
        SembrarSeleccionMientrasHayHttpContext();

        // Circuit:RevalidacionIntervaloSegundos, ajustable en producción sin
        // recompilar. 60 s por defecto — frecuente sin llegar a competir de
        // forma apreciable con las consultas propias del usuario por
        // PuertaAccesoDatos — y 60 s como techo: IntervalosRevalidacionOptions
        // valida el rango al arrancar (S-B-7), así que aquí no se recorta nada.
        var intervalo = TimeSpan.FromSeconds(intervalos.Value.CircuitoSegundos);

        _cts = new CancellationTokenSource();
        _bucle = EjecutarBucleAsync(intervalo, _cts.Token);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Cierra la carrera de memoización de <see cref="ClienteActivoSeleccionado"/>
    /// (hallazgo del Módulo 1, medido en CI: 1 de 3 ejecuciones de
    /// <c>SeleccionSobreviveAlCircuitoTests</c>). <c>AsegurarLeidoDeCookie</c>
    /// lee la cookie por <c>IHttpContextAccessor</c> en su primer acceso y
    /// memoiza el resultado para todo el ámbito del circuito — con éxito o
    /// sin él. Ese primer acceso lo dispara hoy quien primero necesite
    /// <c>TenantIdSeleccionado</c> durante el renderizado de componentes, que
    /// ocurre <b>después</b> de que el circuito ya esté abierto; SignalR no
    /// garantiza que el <c>HttpContext</c> de la negociación siga ambiental
    /// para ese momento, así que la lectura puede memoizar nulo por pura
    /// carrera de scheduling — no porque la selección no exista.
    ///
    /// La propiedad que hay que proteger no es "el <c>HttpContext</c> de la
    /// negociación es fiable en algún punto y en otro no" — si estuviera
    /// siempre disponible en <c>OnCircuitOpenedAsync</c>, por sí solo eso no
    /// explicaría que la memoización de nulo llegara a ocurrir nunca. Lo que
    /// realmente varía es <b>cuándo ocurre la primera lectura</b>: sin este
    /// fix, la dispara quien primero necesite <c>TenantIdSeleccionado</c>
    /// durante el renderizado de componentes, en un instante no determinista
    /// que puede caer después de que la ventana se haya cerrado. Con el fix,
    /// la primera lectura ocurre siempre en <c>OnCircuitOpenedAsync</c>, que
    /// el ciclo de vida de Blazor Server garantiza que corre antes de que el
    /// árbol de componentes empiece a construirse — un punto fijo y temprano,
    /// no una ventana que a veces sí y a veces no (corrección de Módulo 1
    /// sobre la primera versión de este comentario, que sí sugería lo
    /// segundo). Medido en local (8 circuitos, con y sin selección activa) el
    /// <c>HttpContext</c> de la negociación estuvo presente el 100% de las
    /// veces en ese punto fijo — consistente con la garantía del framework,
    /// no una casualidad de la muestra. Memoiza en la misma instancia scoped
    /// que el resto del circuito usará (confirmado por Módulo 1: este handler
    /// y <c>ClienteActivoSeleccionado</c> comparten scope).
    ///
    /// Si <c>HttpContext</c> resulta no estar disponible ni siquiera aquí (no
    /// observado en las mediciones, pero no descartado con certeza total para
    /// todas las topologías de despliegue), el resultado es el mismo fallo
    /// cerrado que ya existía antes de este fix — sin Workspace operativo
    /// derivado, no un downgrade de seguridad. Lo es también para el rol solo
    /// desde el 2026-10-09: el principal de ese circuito ya trae el claim de
    /// rol de la cartera, y hasta entonces <c>ObtenerRolEfectivoAsync</c> lo
    /// devolvía en el Tenant de origen.
    ///
    /// Una sola lectura, sin comprobar antes si hay <c>HttpContext</c>: un
    /// primer intento que comprobaba <c>httpContextAccessor.HttpContext is null</c>
    /// aparte, para poder registrar un aviso, rompía exactamente lo que venía
    /// a arreglar — un test con un accesor de ventana única (disponible hasta
    /// que algo la cierra, nunca antes ni después) lo detectó: la comprobación
    /// gastaba la única lectura buena sin memoizar nada.
    /// </summary>
    private void SembrarSeleccionMientrasHayHttpContext()
    {
        _ = clienteActivoSeleccionado.TenantIdSeleccionado;

        // La cookie de la negociación es la última del navegador: su versión pasa a ser la vigente de la sesión, y la
        // de cualquier otro circuito suyo que pintara con otra queda obsoleta (guarda de pestaña, D-6 b, R-2).
        if (clienteActivoSeleccionado is ISeleccionContextoVersionada seleccion && registroSeleccionVigente is not null)
            seleccion.AdoptarComoVigente(registroSeleccionVigente);
    }

    public override async Task OnCircuitClosedAsync(Circuit circuit, CancellationToken cancellationToken)
    {
        if (_cts is null) return;

        await _cts.CancelAsync();
        try
        {
            if (_bucle is not null) await _bucle;
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task EjecutarBucleAsync(TimeSpan intervalo, CancellationToken cancellationToken)
    {
        // Con el TimeProvider del contenedor: los tests de caducidad avanzan un
        // reloj manual en vez de esperar minutos de reloj de pared.
        using var temporizador = new PeriodicTimer(intervalo, reloj ?? TimeProvider.System);
        try
        {
            while (await temporizador.WaitForNextTickAsync(cancellationToken))
                await RevalidarAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // Circuito cerrado — nada que revalidar ya.
        }
    }

    private async Task RevalidarAsync(CancellationToken cancellationToken)
    {
        if (clienteActivoSeleccionado.TenantIdSeleccionado is not { } tenantSeleccionado)
            return; // Sin Workspace operativo derivado activo, nada que revalidar.

        EstadoDeLaSeleccion estado;
        for (var intento = 1; ; intento++)
        {
            try
            {
                // Serializa con el DbContext scoped del renderizado. Una puerta
                // cerrada indica que el circuito se está cerrando.
                estado = await puertaAccesoDatos.EjecutarAsync(async () =>
                    await RevalidacionClienteActivoMiddleware.SigueAutorizadoAsync(
                        clienteActivoSeleccionado, currentUserService, dbContext, operacionesContext, sesionPrivilegiadaActual,
                        tenantSeleccionado, cancellationToken)
                    && !await ElEncargoDelCircuitoDejoDeElevarAsync(), cancellationToken)
                    ? EstadoDeLaSeleccion.Vigente
                    : EstadoDeLaSeleccion.Denegada;
                break;
            }
            catch (Exception) when (cancellationToken.IsCancellationRequested || puertaAccesoDatos.Cerrada)
            {
                // El circuito se está cerrando; no es un fallo de la comprobación.
                throw new OperationCanceledException(cancellationToken);
            }
            catch (Exception) when (intento < IntentosPorCiclo)
            {
                // Un fallo transitorio se repite una sola vez en el acto.
            }
            catch (Exception ex)
            {
                // El mensaje de la excepción puede contener datos de la consulta.
                logger.LogWarning("No se pudo revalidar el Workspace operativo derivado del circuito ({TipoError}); se invalida la selección.",
                    ex.GetType().Name);
                estado = EstadoDeLaSeleccion.SinComprobar;
                break;
            }
        }

        if (estado == EstadoDeLaSeleccion.Vigente || clienteActivoSeleccionado is not ClienteActivoSeleccionado seleccion) return;

        try
        {
            coordinadorDeRelectura?.AlRevalidarLaSeleccion(estado);
        }
        finally
        {
            seleccion.Invalidar();
        }
    }

    /// <summary>
    /// El circuito se negoció con el rol elevado por un encargo (lleva su claim)
    /// y ese mismo encargo ya no eleva. Un encargo DISTINTO tampoco vale: el
    /// circuito se abrió al amparo de una cláusula concreta, y el claim que
    /// lleva la nombra. Lo mismo con el claim de encargo pleno (decisión de
    /// Chris, 2026-10-15): si el Tenant propietario pasa a tener Administrador
    /// propio, el encargo deja de ser pleno y el circuito, que se negoció sin
    /// exclusiones, se corta.
    /// </summary>
    private async Task<bool> ElEncargoDelCircuitoDejoDeElevarAsync()
    {
        var principal = (await authenticationStateProvider.GetAuthenticationStateAsync()).User;
        var claim = principal.FindFirst(RolEfectivoDelWorkspaceMiddleware.TipoClaimEncargoAdministracion)?.Value;
        if (claim is null) return false;

        var encargoQueEleva = await encargoDeAdministracionActual.EncargoQueElevaAsync();
        if (!Guid.TryParse(claim, out var encargoDelCircuito) || encargoQueEleva != encargoDelCircuito)
            return true;

        var claimPleno = principal.FindFirst(RolEfectivoDelWorkspaceMiddleware.TipoClaimEncargoPleno)?.Value;
        if (claimPleno is null) return false;

        var encargoPleno = await encargoDeAdministracionActual.EncargoPlenoAsync();
        return !Guid.TryParse(claimPleno, out var plenoDelCircuito) || encargoPleno != plenoDelCircuito;
    }

    public ValueTask DisposeAsync()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        return ValueTask.CompletedTask;
    }
}
