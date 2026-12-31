using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Caducidades;
using CaeManager.Application.Inbound.Comercial;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Application.Inbound.ReglasAviso;
using CaeManager.Application.Tenants;
using CaeManager.Domain.Common;
using CaeManager.Infrastructure.Coordinacion;
using CaeManager.Infrastructure.Inbound.Cumplimiento;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CaeManager.Infrastructure.Inbound.Caducidades;

/// <summary>
/// Servicio de fondo diario de caducidades de Inbound (IN-42): una vez por día de negocio de Madrid, la réplica que gana la
/// elección de líder recorre los Tenants propietarios uno a uno y le pide a <see cref="EmisorCaducidadesInbound"/> que registre
/// en la bandeja de salida los hechos <see cref="DocumentoCaducado"/> y <see cref="DocumentoPorVencer"/> del día.
///
/// <para>
/// <b>Reloj de negocio.</b> El «hoy» sale de <see cref="DiaDeNegocio.Hoy(TimeProvider)"/> con el <see cref="TimeProvider"/>
/// inyectado, nunca de <c>DateTime.UtcNow</c>; la espera hasta el ciclo siguiente se calcula con el primer segundo del día
/// siguiente de Madrid, igual que el cambio de día del estado materializado.
/// </para>
///
/// <para>
/// <b>Identidad y aislamiento.</b> La misma que la cola y el despachador de la bandeja: el actor Sistema de la plataforma
/// (<see cref="AmbitoActorAuditoria.EstablecerSistema"/>) y, por cada Tenant, un <see cref="AmbitoTenantExplicito"/> con su
/// <c>CreateScope()</c>, con la conexión <c>cae_app_runtime</c> bajo la RLS forzada. Ninguna identidad salta la RLS, y un fallo de
/// un Tenant no deja sin pasada al resto. Los Tenants con la cadena C-1 apagada (IN-40) no emiten hechos de caducidad.
/// La publicación del recálculo de cumplimiento tiene su propio registro diario de éxito y se reintenta en el siguiente ciclo
/// si falla.
/// </para>
///
/// <para>
/// <b>Una pasada por Tenant propietario y día.</b> Con C-1 apagada no se marca la pasada. La primera pasada con C-1
/// activa de cada día de Madrid emite los hechos de Empresa incluso si falta la línea Inbound o falla su consulta.
/// Solo se cierra el día si la línea está vigente antes y después de emitir. Si falta tras la emisión, se comprueba
/// cada hora si se ha recontratado para recuperar los hechos de Trabajadores. Si falla cualquiera de las consultas,
/// se conserva lo emitido y se respeta la espera del Tenant incluso con C-1 apagada
/// (<see cref="EsperaTrasFallos"/>: 5, 10, 20… minutos, como mucho una hora). Si cambia el
/// líder o se reinicia el proceso, la pasada de ese día se repite entera, y es inocua: los hechos llevan clave determinista y
/// no se registran dos veces.
/// </para>
/// </summary>
public sealed class CaducidadesInboundHostedService(
    IServiceScopeFactory ambitoFactory,
    IEleccionLiderService eleccionLider,
    TimeProvider reloj,
    ILogger<CaducidadesInboundHostedService> logger,
    IConfiguration? configuracion = null) : BackgroundService
{
    /// <summary>Clave de la elección de líder.</summary>
    public const string ClaveDeLider = "caducidades-inbound";

    /// <summary>Espera máxima entre dos ciclos: lo que tarda en reintentarse el Tenant cuya pasada falló.</summary>
    public static readonly TimeSpan IntervaloMaximo = TimeSpan.FromMinutes(15);

    /// <summary>Margen tras la medianoche de Madrid, para que el ciclo caiga ya en el día nuevo.</summary>
    public static readonly TimeSpan MargenTrasMedianoche = TimeSpan.FromSeconds(1);

    /// <summary>Espera tras el primer fallo de un Tenant; se dobla con cada fallo seguido.</summary>
    public static readonly TimeSpan EsperaTrasPrimerFallo = TimeSpan.FromMinutes(5);

    /// <summary>Espera máxima tras fallos seguidos de un Tenant.</summary>
    public static readonly TimeSpan EsperaMaximaTrasFallo = TimeSpan.FromHours(1);

    // Un único plazo para todos los Tenants propietarios, siempre después de las caducidades.
    internal static readonly TimeSpan PlazoAvisos = TimeSpan.FromMinutes(10);
    private readonly EsperaCentrosAvisos _esperaCentros = new();
    private Guid? _ultimoTenantDeAvisos;

    // Solo una pasada correcta con C-1 encendida y línea Inbound vigente cierra el día.
    private readonly Dictionary<Guid, (DateOnly Dia, bool Cerrado)> _ultimaPasada = [];
    private readonly Dictionary<Guid, DateTimeOffset> _sinLineaHasta = [];
    private readonly Dictionary<Guid, DateOnly> _ultimoDiaDeRecalculoPublicado = [];

    // Fallos seguidos por Tenant y antes de cuándo no se reintenta (misma memoria de ranura que arriba).
    private readonly Dictionary<Guid, (int Fallos, DateTimeOffset NoAntesDe)> _fallos = [];

    /// <summary>5 minutos tras el primer fallo, el doble tras cada uno más, como mucho <see cref="EsperaMaximaTrasFallo"/>.</summary>
    public static TimeSpan EsperaTrasFallos(int fallos)
    {
        var minutos = EsperaTrasPrimerFallo.TotalMinutes * Math.Pow(2, Math.Clamp(fallos - 1, 0, 10));
        return TimeSpan.FromMinutes(Math.Min(minutos, EsperaMaximaTrasFallo.TotalMinutes));
    }

    /// <summary>Cuánto esperar desde <paramref name="ahora"/> hasta el ciclo siguiente: hasta el primer segundo del día de Madrid siguiente, o <see cref="IntervaloMaximo"/> si llega antes.</summary>
    public static TimeSpan EsperaHastaLaSiguienteComprobacion(DateTimeOffset ahora)
    {
        var medianoche = new DateTimeOffset(DiaDeNegocio.InicioEnUtc(DiaDeNegocio.De(ahora).AddDays(1)), TimeSpan.Zero);
        var hastaMedianoche = medianoche - ahora + MargenTrasMedianoche;
        var espera = hastaMedianoche < IntervaloMaximo ? hastaMedianoche : IntervaloMaximo;
        return espera < MargenTrasMedianoche ? MargenTrasMedianoche : espera;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Lo que escribe este servicio lo escribe la propia plataforma (P41c), declarado en el punto de entrada.
        using var ambitoActor = AmbitoActorAuditoria.EstablecerSistema();

        // El índice comparte la enumeración y la identidad de Sistema. Su líder y su frecuencia
        // son independientes de las caducidades. Requiere el permiso de lectura y activación expresa.
        var caducidades = EjecutarCaducidadesAsync(stoppingToken);
        if (!IndiceHabilitado())
        {
            await caducidades;
            return;
        }

        var indice = new IndicePendientesInbound(ambitoFactory, reloj, logger, IndiceHabilitado);
        await Task.WhenAll(caducidades, SondeoConRetroceso.EjecutarAsync(
            eleccionLider, "indice-pendientes-inbound", ct => ProcesarIndiceAsync(indice, ct),
            new RetrocesoSondeo(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30)), reloj,
            ex => logger.LogError("Falló un ciclo del índice Inbound. Tipo {Tipo}.", ex.GetBaseException().GetType().Name),
            stoppingToken));
    }

    private bool IndiceHabilitado() =>
        bool.TryParse(configuracion?[IndicePendientesInbound.Clave], out var activo) && activo;

    private async Task<bool> ProcesarIndiceAsync(IndicePendientesInbound indice, CancellationToken ct)
    {
        var huboTrabajo = false;
        if (!IndiceHabilitado())
            return false;
        foreach (var tenantId in await TenantsAsync(ct))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await EnTenantAsync(tenantId, async id => huboTrabajo |= await indice.ProcesarTenantAsync(id, ct));
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogError("Falló el índice Inbound del Tenant propietario {TenantId}. Tipo {Tipo}.",
                    tenantId, ex.GetBaseException().GetType().Name);
            }
        }
        return huboTrabajo;
    }

    private async Task EjecutarCaducidadesAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var diaDelCiclo = DiaDeNegocio.Hoy(reloj);
            try
            {
                await eleccionLider.IntentarEjecutarComoLiderAsync(ClaveDeLider, ProcesarAsync, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(
                    "Falló un ciclo del servicio de caducidades de Inbound. {Diagnostico}",
                    DiagnosticoExcepcion.Describir(ex));
            }

            try
            {
                if (DiaDeNegocio.Hoy(reloj) != diaDelCiclo)
                    continue;
                await Task.Delay(EsperaHastaLaSiguienteComprobacion(reloj.GetUtcNow()), reloj, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
        }
    }

    private async Task<List<Guid>> TenantsAsync(CancellationToken ct)
    {
        using var ambito = ambitoFactory.CreateScope();
        return await ambito.ServiceProvider.GetRequiredService<ITenantsQueryContext>()
            .Tenants.Select(t => t.Id).ToListAsync(ct);
    }

    private static async Task EnTenantAsync(Guid tenantId, Func<Guid, Task> procesar)
    {
        using var tenant = AmbitoTenantExplicito.Establecer(tenantId);
        await procesar(tenantId);
    }

    /// <summary>
    /// Un ciclo sobre todos los Tenants, uno a uno, con el día de negocio de ahora. Interno para los tests, sin elección de
    /// líder ni espera. Devuelve lo emitido por Tenant en este ciclo (los que ya tenían su pasada del día no aparecen).
    /// </summary>
    internal async Task<IReadOnlyDictionary<Guid, ResultadoEmisionCaducidades>> ProcesarAsync(CancellationToken stoppingToken)
    {
        using var ambitoActor = AmbitoActorAuditoria.EstablecerSistema();

        var hoy = DiaDeNegocio.Hoy(reloj);
        var tenants = await TenantsAsync(stoppingToken);

        var resultados = new Dictionary<Guid, ResultadoEmisionCaducidades>();
        foreach (var tenantId in tenants)
        {
            stoppingToken.ThrowIfCancellationRequested();
            await EnTenantAsync(tenantId, EmitirCaducidadesAsync);
        }

        if (!AvisosHabilitados())
            return resultados;
        var restante = new DateTimeOffset(DiaDeNegocio.InicioEnUtc(hoy.AddDays(1))) - reloj.GetUtcNow();
        if (restante > TimeSpan.Zero)
        {
            using var plazo = new CancellationTokenSource(restante < PlazoAvisos ? restante : PlazoAvisos, reloj);
            using var ciclo = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, plazo.Token);
            try
            {
                tenants.Sort();
                var inicio = _ultimoTenantDeAvisos is { } ultimo
                    ? Math.Max(0, tenants.FindIndex(id => id.CompareTo(ultimo) > 0))
                    : 0;
                for (var i = 0; i < tenants.Count; i++)
                {
                    ciclo.Token.ThrowIfCancellationRequested();
                    if (hoy != DiaDeNegocio.Hoy(reloj) || !AvisosHabilitados())
                        break;
                    var tenantId = tenants[(inicio + i) % tenants.Count];
                    // Solo quien abre el ciclo consume su turno si el plazo corta la llamada.
                    if (i == 0)
                        _ultimoTenantDeAvisos = tenantId;
                    await EnTenantAsync(tenantId, id => ProcesarAvisosInternosAsync(id, hoy, ciclo.Token));
                    ciclo.Token.ThrowIfCancellationRequested();
                    _ultimoTenantDeAvisos = tenantId;
                }
            }
            catch (OperationCanceledException) when (plazo.IsCancellationRequested && !stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("Se agotó el plazo del ciclo de avisos internos de Inbound.");
            }
        }
        return resultados;

        async Task EmitirCaducidadesAsync(Guid tenantId)
        {
            await PublicarRecalculoAsync(tenantId, hoy, stoppingToken);

            // La espera horaria de ayer no puede retrasar la primera emisión de hoy.
            var pasadaHoy = _ultimaPasada.TryGetValue(tenantId, out var pasada) && pasada.Dia >= hoy;
            if (pasadaHoy && (pasada.Cerrado || SinLinea(tenantId)))
                return;

            // Tras un fallo, el Tenant espera 5, 10, 20… minutos (como mucho una hora) antes del reintento: un fallo que se
            // repite no recorre el Tenant entero en cada ciclo.
            if (_fallos.TryGetValue(tenantId, out var fallo) && reloj.GetUtcNow() < fallo.NoAntesDe)
                return;

            try
            {
                using var ambito = ambitoFactory.CreateScope();
                var emisor = ambito.ServiceProvider.GetRequiredService<EmisorCaducidadesInbound>();
                // Una recontratación durante la emisión no debe cerrar el día sin los hechos de Trabajadores.
                bool? lineaVigente = null;
                try
                {
                    lineaVigente = await ComprobarLineaAsync(ambito.ServiceProvider, tenantId, stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogError(
                        "Falló la consulta de la línea Inbound del Tenant propietario {TenantId}. {Diagnostico}",
                        tenantId, DiagnosticoExcepcion.Describir(ex));
                }

                if (!pasadaHoy || lineaVigente == true)
                {
                    var resultado = await emisor.EmitirAsync(hoy, stoppingToken);
                    resultados[tenantId] = resultado;
                    if (resultado.Caducados + resultado.PorVencer > 0)
                    {
                        logger.LogInformation(
                            "Caducidades de Inbound del Tenant propietario {TenantId}: {Caducados} caducados y {PorVencer} por vencer emitidos ({YaEmitidos} ya estaban).",
                            tenantId, resultado.Caducados, resultado.PorVencer, resultado.YaEmitidos);
                    }

                    if (!resultado.CadenaApagada)
                    {
                        // La pasada de Empresa queda registrada aunque falle la comprobación posterior.
                        _ultimaPasada[tenantId] = (hoy, false);
                        if (lineaVigente == true && await ComprobarLineaAsync(ambito.ServiceProvider, tenantId, stoppingToken))
                            _ultimaPasada[tenantId] = (hoy, true);
                    }
                }

                if (lineaVigente is null)
                    RegistrarFallo();
                else
                    _fallos.Remove(tenantId);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                var fallos = RegistrarFallo();
                logger.LogError(
                    "Falló el servicio de caducidades de Inbound del Tenant propietario {TenantId} ({Fallos} seguidos); se continúa con el resto y se reintenta pasada la espera. {Diagnostico}",
                    tenantId, fallos, DiagnosticoExcepcion.Describir(ex));
            }

            int RegistrarFallo()
            {
                var fallos = fallo.Fallos + 1;
                _fallos[tenantId] = (fallos, reloj.GetUtcNow() + EsperaTrasFallos(fallos));
                return fallos;
            }
        }
    }

    private bool SinLinea(Guid tenantId) =>
        _sinLineaHasta.TryGetValue(tenantId, out var hasta) && reloj.GetUtcNow() < hasta;

    private async Task<bool> ComprobarLineaAsync(IServiceProvider servicios, Guid tenantId, CancellationToken ct)
    {
        var ahora = reloj.GetUtcNow();
        var vigente = await LineaInboundVigenteQueryHandler.TieneLineaVigenteAsync(
            servicios.GetRequiredService<ILineaInboundQueryContext>(), tenantId, ahora.UtcDateTime, ct);
        if (vigente)
            _sinLineaHasta.Remove(tenantId);
        else
        {
            if (_ultimaPasada.TryGetValue(tenantId, out var pasada) && pasada.Cerrado)
                _ultimaPasada[tenantId] = (pasada.Dia, false);
            _sinLineaHasta[tenantId] = ahora.AddHours(1);
        }
        return vigente;
    }

    private bool AvisosHabilitados() =>
        OpcionesAvisosInternosInbound.EstaHabilitado(configuracion?[OpcionesAvisosInternosInbound.Clave]);

    // Los reintentos de entrega tienen su propio calendario, independiente del éxito diario y de la espera de C-1.
    private async Task ProcesarAvisosInternosAsync(Guid tenantId, DateOnly hoy, CancellationToken stoppingToken)
    {
        try
        {
            // Solo se recuerda la ausencia de línea. Antes de ejecutar avisos siempre se comprueba la vigencia.
            if (!AvisosHabilitados() || SinLinea(tenantId))
                return;

            await using var ambito = ambitoFactory.CreateAsyncScope();
            var servicios = ambito.ServiceProvider;
            if (!await ComprobarLineaAsync(servicios, tenantId, stoppingToken))
                return;

            var resultado = await servicios.GetRequiredService<EjecutorAvisosInternosInbound>()
                .EjecutarAsync(() => AvisosHabilitados() && DiaDeNegocio.Hoy(reloj) == hoy, stoppingToken,
                    espera: _esperaCentros);
            RegistrarResultado(tenantId, resultado);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError("Falló la pasada de avisos internos de Inbound del Tenant propietario {TenantId}. Tipo {Tipo}.",
                tenantId, ex.GetBaseException().GetType().Name);
        }
    }

    internal void RegistrarResultado(Guid tenantId, ResultadoAvisosInternosInbound resultado)
    {
        if (resultado.Programados + resultado.Entregados + resultado.Descartados + resultado.Fallidos > 0)
            logger.LogInformation(
                "Avisos internos de Inbound del Tenant propietario {TenantId}. Programados {Programados}, entregados {Entregados}, descartados {Descartados}, fallidos {Fallidos}.",
                tenantId, resultado.Programados, resultado.Entregados, resultado.Descartados, resultado.Fallidos);
        foreach (var (motivo, cantidad) in resultado.Exclusiones)
            logger.LogInformation("Exclusiones de avisos internos de Inbound del Tenant propietario {TenantId}. Motivo {Motivo}, cantidad {Cantidad}.",
                tenantId, motivo, cantidad);
        foreach (var (tipo, cantidad) in resultado.FallosPorTipo)
            logger.LogWarning("Fallos de avisos internos de Inbound del Tenant propietario {TenantId}. Tipo {Tipo}, cantidad {Cantidad}.",
                tenantId, tipo, cantidad);
    }

    private async Task PublicarRecalculoAsync(Guid tenantId, DateOnly hoy, CancellationToken stoppingToken)
    {
        if (_ultimoDiaDeRecalculoPublicado.TryGetValue(tenantId, out var publicado) && publicado >= hoy)
            return;

        try
        {
            using var ambito = ambitoFactory.CreateScope();
            if (ambito.ServiceProvider.GetService<PublicadorCumplimientoInbound>() is { } publicador)
                await publicador.PublicarAsync(hoy, stoppingToken);
            _ultimoDiaDeRecalculoPublicado[tenantId] = hoy;
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(
                "Falló la publicación del recálculo de cumplimiento Inbound del Tenant propietario {TenantId}. {Diagnostico}",
                tenantId, DiagnosticoExcepcion.Describir(ex));
        }
    }
}
