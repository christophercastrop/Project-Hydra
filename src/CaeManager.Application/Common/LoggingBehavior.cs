using System.Diagnostics;
using CaeManager.Domain.Common;
using MediatR;
using Microsoft.Extensions.Logging;

namespace CaeManager.Application.Common;

/// <summary>
/// Traza cada request de MediatR: qué se ejecutó, cuánto tardó, con qué
/// tenant y usuario, y cómo terminó (P1-10 de
/// Project-Hydra-Negocio/MATURITY_REVIEW.md — antes no había un solo <c>ILogger</c>
/// en los 73 Command handlers ni en los 76 Query handlers, así que la
/// pregunta "¿qué comandos fallan y con qué latencia?" no tenía respuesta).
///
/// <b>Nunca registra el contenido del request.</b> Los Commands llevan DNI,
/// nombres, correos y datos de salud de trabajadores; volcarlos al log los
/// convertiría en un tratamiento de datos personales más, con su propia
/// retención y sus propios derechos de acceso (Project-Hydra-Negocio/tecnico/RGPD-TRATAMIENTO-DATOS.md).
/// Se registra el <i>tipo</i> del request, no sus valores.
///
/// Va el primero del pipeline —por fuera incluso de
/// <c>SerializacionAccesoDatosBehavior</c>— para medir lo que el usuario
/// espera de verdad, incluida la cola de acceso a datos. Puede hacerlo sin
/// riesgo porque no toca la base de datos: <c>ITenantActual</c> es una
/// propiedad síncrona ya resuelta, las dos llamadas a
/// <c>ICurrentUserService</c> que usa leen claims, no filas, y la Sesión
/// Privilegiada sale de <see cref="IClienteActivoSeleccionado"/>, que lee el
/// token de la cookie.
///
/// Los nombres de propiedad (<c>Request</c>, <c>TenantId</c>,
/// <c>UsuarioId</c>, <c>DuracionMs</c>, y bajo Sesión Privilegiada
/// <c>SesionPrivilegiadaId</c> y <c>ViaAcceso</c>) se eligen estables a propósito: son
/// los mismos que reutiliza OpenTelemetry ahora que se añadió (Horizonte 2.3,
/// antes P3-30) como tags del span de <see cref="Observabilidad.ActivitySource"/>
/// más abajo, para no tener que reescribir dashboards ni alertas al migrar.
/// El histograma de latencia (<see cref="Observabilidad.DuracionComandoMs"/>)
/// es la misma medición que este behavior ya hacía, expuesta también como
/// métrica en vez de solo como línea de log.
///
/// Desde Horizonte 2.4, cada desenlace también alimenta
/// <see cref="VentanaSaludOperativa"/> (tasa de error y latencia degradada,
/// las dos alertas por tasa del plan) — reutiliza exactamente la misma
/// clasificación fallo/lento que ya se calculaba aquí para el log, sin
/// duplicar lógica. La excepción es <see cref="LecturaCambianteException"/>:
/// sale como fallo en el log y en la métrica, y no en la ventana.
/// </summary>
public class LoggingBehavior<TRequest, TResponse> : IPipelineBehavior<TRequest, TResponse>
    where TRequest : notnull
{
    /// <summary>
    /// Por encima de esto, el request se registra como aviso aunque haya ido
    /// bien. Un segundo es mucho para Blazor Server: cada Query bloquea el
    /// renderizado del componente que la lanzó.
    /// </summary>
    private const int UmbralLentitudMs = 1000;

    // Categoría fija en vez de ILogger<LoggingBehavior<TRequest,TResponse>>:
    // esa produce un nombre distinto por cada combinación de tipos, y los
    // niveles de Serilog se configuran por categoría (appsettings.json,
    // sección Serilog:MinimumLevel:Override). Con una sola categoría, subir o
    // bajar el detalle de toda la traza de aplicación es una línea.
    public const string CategoriaLog = "CaeManager.Application.Requests";

    private readonly ILogger _logger;
    private readonly ICurrentUserService _currentUserService;
    private readonly ITenantActual _tenantActual;
    private readonly VentanaSaludOperativa _ventanaSalud;
    private readonly IClienteActivoSeleccionado? _seleccion;

    /// <param name="seleccion">
    /// Opcional a propósito: MediatR construye este behavior para toda petición, y los arneses que componen
    /// <c>AddApplication()</c> sin Web no registran la selección de contexto (la registra Web, desde la cookie). Un
    /// parámetro obligatorio tumbaría todas las peticiones de esos contenedores, como ya pasó con
    /// <see cref="VentanaSaludOperativa"/> (ver <c>PipelineDeComandoSinWebTests</c>). Sin registro no hay token del
    /// que leer una Sesión Privilegiada, así que la ausencia equivale a «no hay sesión».
    /// </param>
    public LoggingBehavior(
        ILoggerFactory loggerFactory, ICurrentUserService currentUserService, ITenantActual tenantActual,
        VentanaSaludOperativa ventanaSalud, IClienteActivoSeleccionado? seleccion = null)
    {
        _logger = loggerFactory.CreateLogger(CategoriaLog);
        _currentUserService = currentUserService;
        _tenantActual = tenantActual;
        _ventanaSalud = ventanaSalud;
        _seleccion = seleccion;
    }

    public async Task<TResponse> Handle(
        TRequest request, RequestHandlerDelegate<TResponse> next, CancellationToken cancellationToken)
    {
        var nombre = typeof(TRequest).Name;
        var esEscritura = request is ICommandBase;

        var ambito = await ConstruirAmbitoAsync();
        using var ambitoLog = _logger.BeginScope(ambito);

        // Un span por request de MediatR, con los mismos nombres de
        // propiedad que el ámbito de log de arriba (ver el comentario de
        // clase) — si no hay ningún listener suscrito a este
        // ActivitySource (Program.cs, "Serilog:Seq:ServerUrl" sin
        // configurar), StartActivity devuelve null y las llamadas ?. de
        // abajo son prácticamente gratis.
        using var actividad = Observabilidad.ActivitySource.StartActivity(nombre, ActivityKind.Internal);
        actividad?.SetTag("Request", nombre);
        // ToString() explícito: los valores del ámbito son Guid?/objetos, y
        // el exportador OTLP solo tiene garantizado un tipo primitivo por
        // atributo — igual que ya se ve el TenantId en Seq a través del log
        // correlacionado.
        if (ambito.TryGetValue("TenantId", out var tenantIdTag))
            actividad?.SetTag("TenantId", tenantIdTag?.ToString());
        if (ambito.TryGetValue("UsuarioId", out var usuarioIdTag))
            actividad?.SetTag("UsuarioId", usuarioIdTag?.ToString());
        if (ambito.TryGetValue("SesionPrivilegiadaId", out var sesionPrivilegiadaIdTag))
            actividad?.SetTag("SesionPrivilegiadaId", sesionPrivilegiadaIdTag?.ToString());
        if (ambito.TryGetValue("ViaAcceso", out var viaAccesoTag))
            actividad?.SetTag("ViaAcceso", viaAccesoTag?.ToString());

        var cronometro = Stopwatch.StartNew();

        try
        {
            var respuesta = await next(cancellationToken);
            cronometro.Stop();

            RegistrarDesenlace(nombre, esEscritura, cronometro.ElapsedMilliseconds, respuesta, actividad);

            return respuesta;
        }
        catch (OperationCanceledException)
        {
            // Un circuito de Blazor cancela requests constantemente (el
            // usuario navega, un debounce se reemplaza). No es un fallo.
            cronometro.Stop();
            actividad?.SetTag("DuracionMs", cronometro.ElapsedMilliseconds);
            _logger.LogDebug(
                "{Request} cancelado tras {DuracionMs} ms", nombre, cronometro.ElapsedMilliseconds);
            throw;
        }
        catch (SegundoFactorRequeridoParaCredencialesException)
        {
            // Denegación esperada (P1-I1), no un error del sistema: se trata
            // como un Result fallido —aviso con código, fallo en la ventana de
            // alertas igual que cualquier otra denegación— y sin la traza
            // completa, que llenaría Sentry cada vez que alguien sin 2FA pulsa
            // «Copiar contraseña».
            cronometro.Stop();
            const string codigo = "Credenciales.SegundoFactorRequerido";
            actividad?.SetTag("DuracionMs", cronometro.ElapsedMilliseconds);
            actividad?.SetTag("CodigoError", codigo);
            actividad?.SetStatus(ActivityStatusCode.Error, codigo);
            _logger.LogWarning(
                "{Request} falló con {CodigoError} en {DuracionMs} ms",
                nombre, codigo, cronometro.ElapsedMilliseconds);
            Observabilidad.RegistrarDuracionComando(nombre, cronometro.ElapsedMilliseconds, Observabilidad.ResultadoFallo);
            ContarEnVentanaSalud(fallo: true, lento: cronometro.ElapsedMilliseconds >= UmbralLentitudMs);
            throw;
        }
        catch (ArchivoRechazadoException)
        {
            // Denegación esperada de un archivo subido (ASVS V12.1), no un error del sistema: aviso con código y sin la
            // traza ni el mensaje de la excepción, que no deben llegar al log por un archivo que alguien fabricó.
            cronometro.Stop();
            const string codigo = "Archivo.Rechazado";
            actividad?.SetTag("DuracionMs", cronometro.ElapsedMilliseconds);
            actividad?.SetTag("CodigoError", codigo);
            actividad?.SetStatus(ActivityStatusCode.Error, codigo);
            _logger.LogWarning(
                "{Request} falló con {CodigoError} en {DuracionMs} ms",
                nombre, codigo, cronometro.ElapsedMilliseconds);
            Observabilidad.RegistrarDuracionComando(nombre, cronometro.ElapsedMilliseconds, Observabilidad.ResultadoFallo);
            ContarEnVentanaSalud(fallo: true, lento: cronometro.ElapsedMilliseconds >= UmbralLentitudMs);
            throw;
        }
        catch (LecturaCambianteException ex)
        {
            // Desenlace esperado: los datos cambiaron mientras se leían y quien los pidió puede reintentar. Aviso con código, como
            // un Result fallido, pero no suma fallo a la ventana de salud, porque el sistema ha funcionado (la lentitud sí cuenta).
            cronometro.Stop();
            actividad?.SetTag("DuracionMs", cronometro.ElapsedMilliseconds);
            actividad?.SetTag("CodigoError", ex.Codigo);
            actividad?.SetStatus(ActivityStatusCode.Error, ex.Codigo);
            _logger.LogWarning(
                "{Request} falló con {CodigoError} en {DuracionMs} ms",
                nombre, ex.Codigo, cronometro.ElapsedMilliseconds);
            Observabilidad.RegistrarDuracionComando(nombre, cronometro.ElapsedMilliseconds, Observabilidad.ResultadoFallo);
            ContarEnVentanaSalud(fallo: false, lento: cronometro.ElapsedMilliseconds >= UmbralLentitudMs);
            throw;
        }
        catch (Exception ex)
        {
            cronometro.Stop();
            // Lo verdaderamente inesperado: no hay Result que lo describa, así que
            // se registra el diagnóstico (tipos, SqlState y pila de cada causa; ver
            // Project-Hydra-Negocio/tecnico/ARCHITECTURE.md, "Manejo de errores"). El span lo refleja con
            // el mismo criterio: Error, no un Result de negocio. La descripción
            // del estado lleva el tipo y no ex.Message: el mensaje de una
            // excepción puede arrastrar datos personales (un valor que no
            // validó, un nombre), y el estado del span es un dato de
            // correlación que no tiene por qué llevarlos. El LogError de
            // abajo sigue el mismo criterio con DiagnosticoExcepcion.
            actividad?.SetTag("DuracionMs", cronometro.ElapsedMilliseconds);
            actividad?.SetTag("exception.type", ex.GetType().FullName);
            actividad?.SetStatus(ActivityStatusCode.Error, ex.GetType().Name);
            _logger.LogError(
                "{Request} lanzó {Excepcion} tras {DuracionMs} ms. {Diagnostico}",
                nombre, ex.GetType().Name, cronometro.ElapsedMilliseconds, DiagnosticoExcepcion.Describir(ex));
            // Alertas por tasa (Horizonte 2.4): una excepción es un fallo
            // igual que un Result fallido a efectos de la tasa de error —
            // ver RegistrarDesenlace para el otro punto de entrada.
            Observabilidad.RegistrarDuracionComando(nombre, cronometro.ElapsedMilliseconds, Observabilidad.ResultadoExcepcion);
            ContarEnVentanaSalud(fallo: true, lento: cronometro.ElapsedMilliseconds >= UmbralLentitudMs);
            throw;
        }
    }

    private void RegistrarDesenlace(string nombre, bool esEscritura, long duracionMs, TResponse respuesta, Activity? actividad)
    {
        actividad?.SetTag("DuracionMs", duracionMs);
        // Sin TenantId/UsuarioId a propósito (ver Observabilidad): esos van
        // en el span, no en la métrica, para no disparar la cardinalidad de
        // las series temporales de un histograma que sí se consulta agregado
        // (p95 por comando).
        Observabilidad.RegistrarDuracionComando(
            nombre, duracionMs, respuesta is Result { EsFallido: true } ? Observabilidad.ResultadoFallo : Observabilidad.ResultadoExito);

        // Alertas por tasa (Horizonte 2.4): se alimenta aquí, antes de
        // cualquier "return" de abajo, para que todo desenlace (éxito,
        // Result fallido, lento) cuente exactamente una vez en la ventana
        // (los envíos anidados de un lote, ninguna: ver ContarEnVentanaSalud).
        ContarEnVentanaSalud(
            fallo: respuesta is Result { EsFallido: true }, lento: duracionMs >= UmbralLentitudMs);

        // Un Result fallido es un desenlace de negocio esperado, no un error
        // del sistema: se registra como aviso y con su código, que es lo que
        // permite contar "cuántas veces se deniega por rol" o "cuántos
        // choques de concurrencia hay" sin instrumentar nada más.
        if (respuesta is Result { EsFallido: true } resultado)
        {
            actividad?.SetTag("CodigoError", resultado.Error.Codigo);
            actividad?.SetStatus(ActivityStatusCode.Error, resultado.Error.Codigo);
            _logger.LogWarning(
                "{Request} falló con {CodigoError} en {DuracionMs} ms",
                nombre, resultado.Error.Codigo, duracionMs);
            return;
        }

        actividad?.SetStatus(ActivityStatusCode.Ok);

        if (duracionMs >= UmbralLentitudMs)
        {
            _logger.LogWarning(
                "{Request} completado en {DuracionMs} ms (por encima del umbral de {UmbralMs} ms)",
                nombre, duracionMs, UmbralLentitudMs);
            return;
        }

        // Las escrituras se registran siempre: son pocas, cambian datos y son
        // lo que se quiere poder reconstruir después. Las lecturas, no: en
        // Blazor Server cada tecleo del buscador es una Query, y registrarlas
        // todas a Information ahogaría el log con ruido.
        if (esEscritura)
            _logger.LogInformation("{Request} completado en {DuracionMs} ms", nombre, duracionMs);
        else
            _logger.LogDebug("{Request} completado en {DuracionMs} ms", nombre, duracionMs);
    }

    /// <summary>
    /// Cuenta el desenlace en <see cref="VentanaSaludOperativa"/>, salvo dentro de un lote (<see cref="AmbitoLoteDeSalud"/>):
    /// ahí la petición que abrió el lote cuenta una sola vez al terminar, y sus envíos anidados (una fila de una importación)
    /// no cuentan, aunque sigan en el log, la traza y la métrica de duración.
    /// </summary>
    private void ContarEnVentanaSalud(bool fallo, bool lento)
    {
        if (AmbitoLoteDeSalud.Activo)
            return;
        _ventanaSalud.RegistrarDesenlace(fallo, lento);
    }

    /// <summary>
    /// Serilog convierte el estado de <c>BeginScope</c> en propiedades del
    /// evento, así que todo lo que se registre dentro del request —incluido
    /// lo que registren los handlers o EF Core— sale ya correlacionado con
    /// tenant y usuario, sin que nadie tenga que acordarse de pasarlos.
    /// </summary>
    private async Task<Dictionary<string, object?>> ConstruirAmbitoAsync()
    {
        var tenantId = _tenantActual.TenantId;
        var tenantOrigenId = await _currentUserService.ObtenerTenantOrigenIdAsync();

        var ambito = new Dictionary<string, object?>
        {
            ["TenantId"] = tenantId,
            ["UsuarioId"] = await _currentUserService.ObtenerUsuarioActualIdAsync(),
        };

        // Solo cuando difieren, que es exactamente la señal de que se está
        // operando un Delegated Workspace ajeno (ADR-004 § 6) — el caso que
        // más falta hace poder reconstruir a posteriori.
        if (tenantOrigenId is not null && tenantOrigenId != tenantId)
            ambito["TenantOrigenId"] = tenantOrigenId;

        // Plano 3: un Actor de Plataforma TALVEG que opera un Tenant ajeno bajo una Sesión Privilegiada no es un
        // acceso normal ni uno por Asignación de Operación (plano 2), y el log tiene que poder separarlos. Mismo criterio y misma fuente que el
        // rastro de auditoría duradero (ActorAuditoriaDesdeSesion, TipoViaAcceso.SesionPrivilegiada): el token de la
        // selección, que RevalidacionClienteActivoMiddleware invalida entero si la sesión no vale. Es una marca de
        // correlación, no autoridad: nadie decide nada leyéndola de aquí. UsuarioId sigue siendo el actor real;
        // ninguna sesión simula a otro usuario.
        if (_seleccion?.SesionPrivilegiadaIdSeleccionada is { } sesionPrivilegiadaId)
        {
            ambito["SesionPrivilegiadaId"] = sesionPrivilegiadaId;
            ambito["ViaAcceso"] = nameof(TipoViaAcceso.SesionPrivilegiada);
        }

        return ambito;
    }
}
