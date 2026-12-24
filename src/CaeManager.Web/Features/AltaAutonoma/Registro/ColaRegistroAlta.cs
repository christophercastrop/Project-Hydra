using System.Threading.Channels;
using CaeManager.Application.AltaAutonoma;
using CaeManager.Application.Common;
using CaeManager.Infrastructure.AltaAutonoma;
using CaeManager.Web.Services;

namespace CaeManager.Web.Features.AltaAutonoma.Registro;

/// <summary>
/// Cola en segundo plano del registro del alta autónoma. La página encola y responde en el acto, con la misma pantalla
/// y el mismo tiempo exista o no una cuenta con ese correo: la búsqueda de la cuenta, la Solicitud de alta y el envío
/// los hace <see cref="ServicioRegistroAlta"/> aquí, fuera de la petición. Mismo diseño que
/// <see cref="RecuperacionContrasena"/>: cola acotada, sin esperar si está llena, y tres envíos por correo y hora
/// (§ 4.1 del plan) con <see cref="LimiteSolicitudesPorCuenta"/>: cupo propio por correo, sin colisiones prácticas,
/// y un estado acotado. Igual que allí, un envío que falla devuelve su plaza y, al parar, se atiende lo ya encolado.
/// </summary>
public sealed class ColaRegistroAlta(
    IServiceScopeFactory scopes, TimeProvider reloj, ILogger<ColaRegistroAlta> logger) : BackgroundService
{
    private static readonly TimeSpan IntervaloAvisoColaLlena = TimeSpan.FromMinutes(1);

    private sealed record Solicitud(DatosRegistroAlta Datos, string CorreoNormalizado, Uri BasePublica)
    {
        /// <summary>Ventana de cupo que gastó; se escribe y se lee bajo el cerrojo.</summary>
        public long InicioVentanaTicks { get; set; }
    }

    private readonly LimiteSolicitudesPorCuenta _limite = new(reloj);
    private readonly Channel<Solicitud> _cola = Channel.CreateBounded<Solicitud>(new BoundedChannelOptions(256)
    {
        FullMode = BoundedChannelFullMode.Wait,
        SingleReader = true,
    });
    private readonly object _cerrojo = new();
    private DateTimeOffset _ultimoAvisoColaLlena = DateTimeOffset.MinValue;
    private int _descartadasDesdeElAviso;
    private volatile bool _interrumpido;
    private volatile bool _parando;

    /// <summary>Tiempo máximo de cada registro: un SMTP colgado no bloquea la cola.</summary>
    public TimeSpan TiempoMaximoPorRegistro { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Al parar la aplicación, lo que se espera a que salga lo ya encolado.</summary>
    public TimeSpan PlazoAlParar { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Solo para pruebas: sustituye el tratamiento real de cada registro.</summary>
    public Func<DatosRegistroAlta, Uri, CancellationToken, Task>? ProcesadorDePrueba { get; init; }

    /// <summary>
    /// Encola un registro ya validado. No dice si se encoló: sin cupo para ese correo o con la cola llena se descarta,
    /// y quien registra ve lo mismo que en cualquier otro caso.
    /// </summary>
    public void Encolar(DatosRegistroAlta datos, string correoNormalizado, Uri basePublica)
    {
        lock (_cerrojo)
        {
            if (!_limite.HayCupo(correoNormalizado)) return;
            var solicitud = new Solicitud(datos, correoNormalizado, basePublica);
            if (!_cola.Writer.TryWrite(solicitud))
            {
                if (_parando) logger.LogWarning("Se descartó un registro del alta autónoma: la aplicación se está parando.");
                else AvisarColaLlena();
                return;
            }

            solicitud.InicioVentanaTicks = _limite.Consumir(correoNormalizado);
        }
    }

    private void DevolverCupo(Solicitud solicitud)
    {
        lock (_cerrojo)
            _limite.Devolver(solicitud.CorreoNormalizado, solicitud.InicioVentanaTicks);
    }

    /// <summary>
    /// Deja de admitir registros y atiende los ya encolados durante <see cref="PlazoAlParar"/>. Lo que no quepa en el plazo
    /// se cuenta en el registro de la aplicación.
    /// </summary>
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _parando = true;
        _cola.Writer.TryComplete();
        if (ExecuteTask is { } procesamiento)
            await Task.WhenAny(procesamiento, Task.Delay(PlazoAlParar, cancellationToken));

        await base.StopAsync(cancellationToken);

        var sinAtender = _cola.Reader.Count + (_interrumpido ? 1 : 0);
        if (sinAtender > 0)
            logger.LogWarning("La aplicación se paró con {SinAtender} registros del alta autónoma sin terminar.", sinAtender);
    }

    private void AvisarColaLlena()
    {
        _descartadasDesdeElAviso++;
        var ahora = reloj.GetUtcNow();
        if (ahora - _ultimoAvisoColaLlena < IntervaloAvisoColaLlena) return;

        logger.LogWarning("Cola del registro del alta autónoma llena: {Descartadas} registros descartados desde el último aviso.",
            _descartadasDesdeElAviso);
        _ultimoAvisoColaLlena = ahora;
        _descartadasDesdeElAviso = 0;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Quien actúa es la plataforma, no la persona anónima que se registra.
        using var ambitoActor = AmbitoActorAuditoria.EstablecerSistema();

        await foreach (var solicitud in _cola.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                using var limiteDeTiempo = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                limiteDeTiempo.CancelAfter(TiempoMaximoPorRegistro);
                if (ProcesadorDePrueba is { } prueba)
                    await prueba(solicitud.Datos, solicitud.BasePublica, limiteDeTiempo.Token);
                else if (!await ProcesarAsync(solicitud.Datos, solicitud.BasePublica, limiteDeTiempo.Token))
                    DevolverCupo(solicitud);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                _interrumpido = true;
                return;
            }
            catch (OperationCanceledException)
            {
                DevolverCupo(solicitud);
                logger.LogWarning("Se agotó el tiempo máximo para procesar un registro del alta autónoma; se pasa al siguiente.");
            }
            catch (Exception ex)
            {
                DevolverCupo(solicitud);
                logger.LogError("No se pudo procesar un registro del alta autónoma. {Diagnostico}", DiagnosticoExcepcion.Describir(ex));
            }
        }
    }

    private async Task<bool> ProcesarAsync(DatosRegistroAlta datos, Uri basePublica, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ServicioRegistroAlta>().IniciarAsync(datos, basePublica, cancellationToken);
    }
}

public static class RegistroAltaServiceCollectionExtensions
{
    /// <summary>
    /// Cola del registro y remitente de los correos del alta. En <c>Development</c> el remitente escribe a fichero
    /// (<see cref="RemitenteCorreoAltaDesarrollo"/>) y nunca usa SMTP; en el resto, el canal de correo con su guarda.
    /// </summary>
    public static IServiceCollection AddRegistroAlta(this IServiceCollection services, IHostEnvironment entorno)
    {
        services.AddSingleton<ColaRegistroAlta>();
        services.AddSingleton<IHostedService, ColaRegistroAlta>(sp => sp.GetRequiredService<ColaRegistroAlta>());

        if (entorno.IsDevelopment())
            services.AddScoped<IRemitenteCorreoAlta, RemitenteCorreoAltaDesarrollo>();
        else
            services.AddScoped<IRemitenteCorreoAlta, RemitenteCorreoAltaPorCanal>();

        return services;
    }
}
