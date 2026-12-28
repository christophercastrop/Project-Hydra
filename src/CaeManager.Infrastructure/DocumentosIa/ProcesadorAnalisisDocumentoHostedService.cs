using CaeManager.Application.Common;
using CaeManager.Application.Documentos;
using CaeManager.Application.Documentos.ValidacionOficial;
using CaeManager.Application.Documentos.Verificacion;
using CaeManager.Application.DocumentosIa;
using CaeManager.Application.Tenants;
using CaeManager.Application.Trabajadores.Deteccion;
using CaeManager.Domain.DocumentosIa;
using CaeManager.Domain.Notificaciones;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Coordinacion;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CaeManager.Infrastructure.DocumentosIa;

/// <summary>
/// Consume la cola durable de <see cref="ITrabajoAnalisisDocumentoRepository"/>
/// (P2 #22 de Project-Hydra-Negocio/MATURITY_REVIEW.md) y ejecuta los análisis fuera
/// del circuito de Blazor, avisando al usuario por la campana
/// (<see cref="NotificacionUsuario"/>) cuando terminan.
///
/// Por sondeo, no por notificación push: no hay backplane entre réplicas
/// (ver Project-Hydra-Negocio/tecnico/DEPLOY.md, "una sola réplica") así que un mecanismo de "avísame
/// cuando llegue trabajo" no tendría con quién comunicarse igual — el
/// sondeo es la opción simple que además sobrevive sola a un reinicio del
/// proceso, que es justo el problema que la cola en memoria anterior tenía.
///
/// Un tenant a la vez, nunca una consulta que cruce tenants: el filtro
/// global no se puede saltar sin <c>IgnoreQueryFilters()</c>, y este
/// servicio no lo necesita — <c>Tenants</c> es catálogo global (sin
/// TenantId), así que listar los tenants activos no cruza nada, y cada
/// trabajo pendiente se pide ya dentro del ámbito de un tenant concreto
/// (<see cref="AmbitoTenantExplicito"/>, Project-Hydra-Negocio/tecnico/docs/MULTITENANCY.md § 8.4) — mismo
/// patrón que <c>ObtenerKpisGlobalesQuery</c>.
///
/// Desde Horizonte 2.4, cada sondeo también vigila si la cola está
/// "estancada" (ver <see cref="UmbralColaEstancada"/>) y avisa por
/// <see cref="IAlertaOperativa"/> — la alerta de guardia, distinta de
/// <see cref="RecuperarEstancadosAsync"/>, que recupera trabajos en
/// "Procesando" y avisa al solicitante si se agotan los intentos.
/// </summary>
public class ProcesadorAnalisisDocumentoHostedService(
    IServiceScopeFactory ambitoFactory,
    IEleccionLiderService eleccionLider,
    IAlertaOperativa alertaOperativa,
    TimeProvider reloj,
    ILogger<ProcesadorAnalisisDocumentoHostedService> logger) : BackgroundService
{
    internal static readonly TimeSpan IntervaloSondeo = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Tope del retroceso con la cola vacía (<see cref="RetrocesoSondeo"/>, R-16): 5, 10, 20, 20… s. Un documento
    /// subido con la cola en reposo espera su análisis como mucho 20 s más lo que tarde el ciclo, 15 s más que con el
    /// sondeo fijo de 5 s; mientras hay trabajo, la cadencia sigue siendo de 5 s.
    /// </summary>
    internal static readonly TimeSpan TopeSondeo = TimeSpan.FromSeconds(20);

    /// <summary>
    /// Máximo de trabajos que se procesan de un mismo tenant antes de pasar
    /// al siguiente dentro del mismo tick — ver el comentario de
    /// <see cref="ProcesarPendientesDelTenantAsync"/> sobre por qué hace
    /// falta un tope.
    /// </summary>
    private const int LoteMaximoPorTenant = 20;

    /// <summary>
    /// Cuánto espera un análisis cuando su Tenant agotó las lecturas de pago (<see cref="LimitesLecturasIaOptions"/>). El cupo
    /// es de una ventana móvil y se libera poco a poco: no hace falta esperar al día siguiente.
    /// </summary>
    private static readonly TimeSpan EsperaPorTopeDiario = TimeSpan.FromHours(1);

    /// <summary>Cuánto espera un análisis que no encontró turno o memoria para leer su archivo.</summary>
    private static readonly TimeSpan EsperaPorFaltaDeTurno = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Hasta qué edad se aplaza un análisis por falta de turno sin gastar un intento. Pasada, cada falta cuenta como un fallo:
    /// así no espera sin fin si la instancia se ha quedado sin poder leer PDF.
    /// </summary>
    private static readonly TimeSpan EdadMaximaParaAplazarPorTurno = TimeSpan.FromHours(24);

    /// <summary>
    /// Cuánto puede llevar un trabajo en "Procesando" antes de asumir que el
    /// proceso que lo reclamó se cayó o se redesplegó a mitad de análisis.
    /// Generoso a propósito: los análisis IA tardan segundos, no minutos, así
    /// que 15 minutos no compite nunca con uno que sigue en curso de verdad.
    /// </summary>
    private static readonly TimeSpan UmbralEstancado = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Umbral de "cola de IA estancada" (Horizonte 2.4): cuánto puede llevar
    /// el trabajo Pendiente más antiguo esperando antes de avisar. Mayor que
    /// <see cref="UmbralEstancado"/> a propósito — ese umbral ya recupera
    /// trabajos individuales colgados en "Procesando"; este otro detecta el
    /// síntoma más grave de que el motor entero no avanza (p. ej. el
    /// proveedor de IA está caído y cada intento falla y se reencola), no un
    /// trabajo suelto. Edad del más antiguo, no "N sondeos seguidos por
    /// encima de un umbral de profundidad": es más simple de calcular
    /// correctamente (una consulta ya existente,
    /// <see cref="ITrabajoAnalisisDocumentoRepository.ObtenerSiguientePendienteAsync"/>,
    /// sin contador propio que perder si el proceso se reinicia) y mide
    /// exactamente lo que le importa al operador de guardia: cuánto lleva
    /// esperando el documento que más lleva esperando.
    /// </summary>
    private static readonly TimeSpan UmbralColaEstancada = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Sin esto, cada sondeo (cada 5 s, hasta 20 s en reposo) mientras la cola sigue estancada
    /// generaría un evento de Sentry nuevo — mismo problema en miniatura que
    /// el propio dead man's switch busca evitar en el sentido contrario:
    /// ruido en vez de silencio. Un aviso cada media hora mientras la
    /// condición persiste es suficiente para que la guardia se entere sin
    /// ahogar el canal.
    /// </summary>
    private static readonly TimeSpan CooldownAlertaColaEstancada = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Cada cuánto se recalcula <see cref="MedirProfundidadColaAsync"/>, por
    /// separado del <see cref="IntervaloSondeo"/> de 5 s (hasta
    /// <see cref="TopeSondeo"/> en reposo) que sí necesita esa cadencia para
    /// no dejar trabajo real sin procesar.
    ///
    /// La medición no reclama nada — es <see cref="ITrabajoAnalisisDocumentoRepository.ContarActivosAsync"/>
    /// + <see cref="ITrabajoAnalisisDocumentoRepository.ObtenerSiguientePendienteAsync"/>
    /// por cada tenant activo, es decir ~2N consultas puramente de
    /// observación en cada tick. A 5 s (con trabajo) eso crece sin límite con el número de
    /// tenants activos y compite por conexiones con el reclamo real
    /// (<see cref="ReclamarSiguientePendienteAsync"/>) sin que nadie lo esté
    /// pidiendo: ni el gauge de profundidad ni la alerta de
    /// <see cref="UmbralColaEstancada"/> (30 min) necesitan una foto cada 5 s
    /// para ser útiles. Con este intervalo, 30 s de margen entre foto y foto
    /// siguen dando decenas de muestras dentro de la ventana de 30 min del
    /// umbral — de sobra para no perder la alerta por resolución.
    ///
    /// Reduce la frecuencia, no el número de consultas por medición (sigue
    /// siendo 2 por tenant cada vez que se mide) — fusionarlas en una sola
    /// consulta por tenant queda como mejora adicional, no incluida aquí:
    /// tocaría el contrato de <see cref="ITrabajoAnalisisDocumentoRepository"/>
    /// y el test de aislamiento que documenta el orden exacto de fallo entre
    /// ambas llamadas.
    /// </summary>
    private static readonly TimeSpan IntervaloMedicionProfundidad = TimeSpan.FromSeconds(30);

    private DateTime? _ultimaMedicionProfundidadUtc;
    private DateTime? _ultimaAlertaColaEstancadaUtc;

    /// <summary>
    /// Desde cuándo lleva cada trabajo sin encontrar turno, sin ningún otro desenlace entre medias, y la última vez que se vio.
    /// Aplazarlo mueve la fecha desde la que está disponible, así que la antigüedad de la cola no lo ve. En memoria: un reinicio
    /// también devuelve el turno. Lo que lleva sin verse <see cref="UmbralColaEstancada"/> se olvida: mientras tanto pudo
    /// atenderlo otra réplica.
    /// </summary>
    private readonly Dictionary<Guid, (DateTime Desde, DateTime UltimaVez)> _sinTurno = [];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // P41c: todo lo que haga este servicio de fondo lo hace la propia
        // plataforma, y la auditoría lo conserva como tal. Se declara aquí, en el
        // punto de entrada, y no alrededor de cada guardado: así ningún camino
        // interno —ni uno añadido después— se queda fuera por olvido.
        using var ambitoActor = AmbitoActorAuditoria.EstablecerSistema();

        // Elección de líder entre réplicas (P3-30 de Project-Hydra-Negocio/MATURITY_REVIEW.md):
        // solo la que gana el advisory lock sondea este tick; las demás lo
        // saltan y lo vuelven a intentar en el siguiente. No es la única
        // exclusión: ReclamarSiguientePendienteAsync reclama con FOR UPDATE
        // SKIP LOCKED, así que aunque el advisory lock se pierda a mitad de un
        // lote (la conexión que lo sostiene cae) una segunda réplica que gane
        // el liderazgo no puede reclamar un TrabajoAnalisisDocumento que esta
        // ya tiene en curso. Un fallo del sondeo (p. ej. la base de datos
        // momentáneamente inalcanzable) se registra y el siguiente tick lo
        // reintenta.
        await SondeoConRetroceso.EjecutarAsync(
            eleccionLider, "procesador-analisis-documento", SondearTodosLosTenantsAsync,
            new RetrocesoSondeo(IntervaloSondeo, TopeSondeo), reloj,
            ex => logger.LogError("Falló un ciclo de sondeo de la cola de análisis IA. {Diagnostico}", DiagnosticoExcepcion.Describir(ex)),
            stoppingToken);
    }

    /// <summary>Devuelve si algún Tenant tenía trabajo que reclamar en este tick (ver <see cref="RetrocesoSondeo"/>).</summary>
    internal async Task<bool> SondearTodosLosTenantsAsync(CancellationToken stoppingToken)
    {
        var huboTrabajo = false;
        List<Guid> tenantsActivos;
        using (var ambito = ambitoFactory.CreateScope())
        {
            tenantsActivos = await ambito.ServiceProvider.GetRequiredService<ITenantsQueryContext>()
                .Tenants.Where(t => t.Estado == EstadoTenant.Activo)
                .Select(t => t.Id)
                .ToListAsync(stoppingToken);
        }

        // Se mide antes de procesar, no después: "profundidad de cola de IA"
        // (Horizonte 2.3) es el atasco real en este instante, y
        // ProcesarPendientesDelTenantAsync vacía la cola de cada tenant hasta
        // dejarla en 0 — medir al final siempre daría un gauge en cero.
        //
        // No en cada tick: ver IntervaloMedicionProfundidad. El primer tick
        // del servicio siempre mide (_ultimaMedicionProfundidadUtc empieza a
        // null) — el gauge nunca arranca con un valor stale de un despliegue
        // anterior.
        var ahora = DateTime.UtcNow;
        if (_ultimaMedicionProfundidadUtc is null || ahora - _ultimaMedicionProfundidadUtc >= IntervaloMedicionProfundidad)
        {
            await MedirProfundidadColaAsync(tenantsActivos, stoppingToken);
            _ultimaMedicionProfundidadUtc = ahora;
        }

        foreach (var tenantId in tenantsActivos)
        {
            stoppingToken.ThrowIfCancellationRequested();

            // Un tenant a la vez, aislado: sin este try/catch, una excepción
            // en el tenant k (en cualquiera de las llamadas de
            // ProcesarPendientesDelTenantAsync que no son EjecutarAnalisisAsync
            // — RecuperarEstancadosAsync, ObtenerSiguientePendienteAsync, los
            // SaveChangesAsync, AvisarSiCorrespondeAsync) se propaga hasta
            // ExecuteAsync y aborta el tick entero, dejando sin procesar a
            // k+1..N. Como el orden de tenantsActivos es estable, el mismo
            // tenant vuelve a fallar en el mismo punto en cada sondeo (cada 5
            // s; el fallo cuenta como trabajo y no retrocede) y bloquea a los mismos siguientes indefinidamente.
            try
            {
                huboTrabajo |= await ProcesarPendientesDelTenantAsync(tenantId, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(
                    "Falló el sondeo de la cola de análisis IA del Tenant propietario {TenantId}. El ciclo continúa con los demás. {Diagnostico}",
                    tenantId, DiagnosticoExcepcion.Describir(ex));

                // Pudo fallar con un trabajo ya reclamado: no se retrocede por él (ver SondeoConRetroceso).
                huboTrabajo = true;
            }
        }

        return huboTrabajo;
    }

    private async Task MedirProfundidadColaAsync(IReadOnlyList<Guid> tenantsActivos, CancellationToken stoppingToken)
    {
        var total = 0;
        TrabajoAnalisisDocumento? masAntiguoPendiente = null;

        foreach (var tenantId in tenantsActivos)
        {
            // Aislado igual que en SondearTodosLosTenantsAsync: esta medición
            // corre ANTES del procesamiento (línea de arriba), así que sin
            // este try/catch una excepción en el tenant k no solo perdería su
            // propia medición — abortaría MedirProfundidadColaAsync entero y
            // ProcesarPendientesDelTenantAsync no llegaría a ejecutarse para
            // ningún tenant en este tick.
            try
            {
                using var ambito = ambitoFactory.CreateScope();
                using var _ = AmbitoTenantExplicito.Establecer(tenantId);

                var repositorio = ambito.ServiceProvider.GetRequiredService<ITrabajoAnalisisDocumentoRepository>();
                total += await repositorio.ContarActivosAsync(stoppingToken);

                // Reutiliza la misma consulta que ya usa el sondeo real (ordena
                // por antigüedad ascendente) solo para leer su antigüedad — no
                // hace falta un método de repositorio nuevo para esto.
                var pendienteDelTenant = await repositorio.ObtenerSiguientePendienteAsync(stoppingToken);
                if (pendienteDelTenant is not null &&
                    (masAntiguoPendiente is null || pendienteDelTenant.DisponibleDesdeUtc < masAntiguoPendiente.DisponibleDesdeUtc))
                {
                    masAntiguoPendiente = pendienteDelTenant;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(
                    "Falló la medición de profundidad de cola del Tenant propietario {TenantId}. La medición continúa con los demás. {Diagnostico}",
                    tenantId, DiagnosticoExcepcion.Describir(ex));
            }
        }

        Observabilidad.ActualizarColaIaProfundidad(total);
        AvisarSiColaEstancada(masAntiguoPendiente);
    }

    /// <summary>Ver <see cref="UmbralColaEstancada"/> y <see cref="CooldownAlertaColaEstancada"/> para el razonamiento de los dos umbrales.</summary>
    private void AvisarSiColaEstancada(TrabajoAnalisisDocumento? masAntiguoPendiente)
    {
        if (masAntiguoPendiente is null) return;

        var ahora = DateTime.UtcNow;
        var antiguedad = ahora - masAntiguoPendiente.DisponibleDesdeUtc;
        if (antiguedad < UmbralColaEstancada) return;

        AlertarColaEstancada(ahora,
            $"Cola de análisis IA estancada: el trabajo pendiente más antiguo (documento {masAntiguoPendiente.DocumentoId}) lleva {antiguedad.TotalMinutes:F0} min esperando (umbral {UmbralColaEstancada.TotalMinutes:F0} min).");
    }

    private void AvisarSiSigueSinTurno(TrabajoAnalisisDocumento trabajo)
    {
        var ahora = reloj.GetUtcNow().UtcDateTime;
        foreach (var (id, visto) in _sinTurno)
            if (ahora - visto.UltimaVez > UmbralColaEstancada)
                _sinTurno.Remove(id);

        var desde = _sinTurno.TryGetValue(trabajo.Id, out var anterior) ? anterior.Desde : ahora;
        _sinTurno[trabajo.Id] = (desde, ahora);

        var espera = ahora - desde;
        if (espera >= UmbralColaEstancada)
            AlertarColaEstancada(ahora,
                $"Cola de análisis IA estancada: el trabajo {trabajo.Id} lleva {espera.TotalMinutes:F0} min sin encontrar turno o memoria para leer su archivo (umbral {UmbralColaEstancada.TotalMinutes:F0} min).");
    }

    private void AlertarColaEstancada(DateTime ahora, string mensaje)
    {
        if (_ultimaAlertaColaEstancadaUtc is { } ultima && ahora - ultima < CooldownAlertaColaEstancada) return;
        _ultimaAlertaColaEstancadaUtc = ahora;
        alertaOperativa.Emitir(mensaje, NivelAlertaOperativa.Critica);
    }

    /// <summary>Devuelve si reclamó al menos un trabajo de este Tenant.</summary>
    private async Task<bool> ProcesarPendientesDelTenantAsync(Guid tenantId, CancellationToken stoppingToken)
    {
        await RecuperarEstancadosAsync(tenantId, stoppingToken);

        // Aísla en Sentry el historial de reintentos de cada trabajo (D3,
        // decisión del propietario del producto): ver SeguimientoReintentosAnalisisIa
        // (Application) para el porqué y el aislamiento por ámbito.
        using var seguimiento = new SeguimientoReintentosAnalisisIa(alertaOperativa);

        // Tope de lote por tenant y por tick (P0 de la auditoría de colas,
        // 2026-08-30): sin esto, este bucle no salía hasta dejar la cola del
        // tenant en 0 — un tenant con ingesta continua monopolizaba el único
        // sondeo (elección de líder = un consumidor global) y los tenants
        // siguientes en SondearTodosLosTenantsAsync podían quedar bloqueados
        // indefinidamente. Con el tope, el resto de tenantsActivos se atiende
        // en el mismo tick tras este; lo que quede pendiente de este tenant
        // sigue ahí (ordenado por CreadoEnUtc) para el siguiente tick, 5 s
        // después (un tick con trabajo no retrocede) — no se pierde nada, solo se reparte.
        var procesadosEnEsteTick = 0;

        while (!stoppingToken.IsCancellationRequested && procesadosEnEsteTick < LoteMaximoPorTenant)
        {
            // using var, disposal síncrono, a propósito por ahora (REC-183):
            // ese camino de cierre alcanza el override síncrono de
            // TenantRlsConnectionInterceptor —no su versión async—, que solo
            // hace I/O real (RESET ROLE) cuando la sesión privilegiada
            // seleccionada no es null, cuando la conexión adoptó un rol, o
            // cuando su sesión quedó incierta tras un fallo al aplicarla (sin
            // sesión privilegiada no se adopta rol, así que aquí solo ese
            // último caso, y solo tras un error). Esa propiedad se resuelve leyendo el
            // contexto HTTP ambiental de la petición en curso (ver
            // ClienteActivoSeleccionado, en CaeManager.Web.Services), algo
            // que un HostedService, al no correr dentro de una petición HTTP,
            // no tiene ni propaga hacia su tarea de fondo — comprobado en
            // 2026-09-04 sobre el código de producción de este proyecto
            // (Infrastructure), no en comentarios ni en este texto. No es una
            // condición que hoy dé la casualidad de ser falsa: es estructural
            // mientras exista una sola implementación de esa dependencia y
            // ningún HostedService adopte el patrón de capturar y fluir ese
            // contexto hacia su tarea. Si alguno llegara a hacerlo, este
            // ámbito empezaría a pagar ese cierre síncrono sin que nadie lo
            // hubiera vuelto a medir — y ese día sí haría falta la variante
            // asíncrona de creación de ámbito, ausente hoy de este proyecto:
            // introducirla sería una convención nueva, no una corrección
            // local (REC-183).
            using var ambito = ambitoFactory.CreateScope();
            using var _ = AmbitoTenantExplicito.Establecer(tenantId);

            var repositorio = ambito.ServiceProvider.GetRequiredService<ITrabajoAnalisisDocumentoRepository>();

            // Reclamo atómico (FOR UPDATE SKIP LOCKED + marcado "Procesando"
            // en la misma transacción) — cierra la ventana que dejaba
            // ObtenerSiguientePendienteAsync + MarcarEnProceso + SaveChanges
            // por separado: si el advisory lock de elección de líder se
            // pierde a mitad de un lote (la conexión que lo sostiene cae),
            // una segunda réplica que gane el liderazgo ya no puede reclamar
            // el mismo trabajo que esta tiene en curso.
            var trabajo = await repositorio.ReclamarSiguientePendienteAsync(stoppingToken);
            if (trabajo is null) return procesadosEnEsteTick > 0;

            procesadosEnEsteTick++;
            seguimiento.AlEmpezarIntento(trabajo.Id);

            // La verificación y la firma confirman sus propios cambios en un contexto aparte: el del reclamo conserva
            // los testigos de ese intento y guarda solo su desenlace y el aviso. La detección no guarda: deja sus
            // propuestas en el contexto del reclamo, y se confirman en el mismo guardado que cierra el trabajo o no
            // se confirman (ver IDeteccionTrabajadoresService). Por eso ese cierre va dentro del try: si falla, se
            // retiran las propuestas y el intento se registra como fallido.
            var guardaConElCierre = trabajo.Tipo == TipoAnalisisDocumento.DeteccionTrabajadores;
            using var alReclamar = guardaConElCierre
                ? (ambito.ServiceProvider.GetRequiredService<IUnitOfWork>() as IRestauracionCambiosDeComando)?.CapturarRestauracion()
                : null;
            bool? cerrado = null;
            var sinTurno = false;

            try
            {
                using var aparte = guardaConElCierre ? null : ambitoFactory.CreateScope();
                var motivoDescarte = await EjecutarAnalisisAsync((aparte ?? ambito).ServiceProvider, trabajo, stoppingToken);
                if (motivoDescarte is not null)
                {
                    // No se hizo (p. ej. el Tenant propietario no tiene
                    // habilitado el tratamiento con IA, o el Tipo de Documento
                    // no lo tiene activo) o llegó tarde (alguien decidió el
                    // Documento a mano, o el Documento cambió). Este intento no
                    // escribió nada, no es un fallo y no se reintenta; ni la campana de
                    // "ya está revisado" ni la métrica de abajo cuentan un
                    // análisis que no se aplicó. Es un desenlace normal y el
                    // motivo queda guardado en el trabajo: Information, para no
                    // dejar una advertencia por cada Documento subido.
                    logger.LogInformation(
                        "Análisis {Tipo} del trabajo {TrabajoId} (documento {DocumentoId}, tenant {TenantId}) descartado: {Motivo}",
                        trabajo.Tipo, trabajo.Id, trabajo.DocumentoId, tenantId, motivoDescarte);
                    trabajo.MarcarDescartado(motivoDescarte);
                }
                else
                {
                    trabajo.MarcarCompletado();
                }

                if (guardaConElCierre)
                {
                    await AvisarSiCorrespondeAsync(ambito.ServiceProvider, trabajo, stoppingToken);
                    cerrado = await CerrarIntentoAsync(ambito.ServiceProvider, trabajo, tenantId, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                alReclamar?.Restaurar();

                // Apagado normal de la aplicación: se devuelve a "Pendiente"
                // de inmediato en vez de dejarlo en "Procesando" quince
                // minutos hasta que RecuperarEstancadosAsync lo note en el
                // próximo arranque — un redeploy rutinario no debe costar ese
                // hueco muerto. CancellationToken.None a propósito: guardar
                // esto debe ocurrir aunque la cancelación ya esté pedida,
                // igual que el unlock de EleccionLiderPostgresService.
                trabajo.DevolverAPendienteTrasCancelacion();
                await CerrarIntentoAsync(ambito.ServiceProvider, trabajo, tenantId, CancellationToken.None);
                throw;
            }
            catch (TopeDiarioLecturasIaException)
            {
                alReclamar?.Restaurar();
                trabajo.Aplazar(DateTime.UtcNow + EsperaPorTopeDiario);
                logger.LogInformation(
                    "Análisis {Tipo} del trabajo {TrabajoId} (tenant {TenantId}) aplazado {Espera}: sin lecturas con IA disponibles.",
                    trabajo.Tipo, trabajo.Id, tenantId, EsperaPorTopeDiario);
            }
            catch (PresupuestoMemoriaAgotadoException ex) when (ex is not (DocumentoMayorQueElPresupuestoException or ProcesoPdfInterrumpidoException)
                && DateTime.UtcNow - trabajo.CreadoEnUtc < EdadMaximaParaAplazarPorTurno)
            {
                // No se leyó nada y no dice nada del documento: otro ocupaba el turno o la memoria.
                alReclamar?.Restaurar();
                trabajo.Aplazar(DateTime.UtcNow + EsperaPorFaltaDeTurno);
                sinTurno = true;
                AvisarSiSigueSinTurno(trabajo);
                logger.LogInformation(
                    "Análisis {Tipo} del trabajo {TrabajoId} (tenant {TenantId}) aplazado {Espera}: sin turno o memoria para leer el archivo.",
                    trabajo.Tipo, trabajo.Id, tenantId, EsperaPorFaltaDeTurno);
            }
            catch (Exception ex)
            {
                alReclamar?.Restaurar();

                // Mismo criterio de "mejor esfuerzo" que tenía la cola en
                // memoria: el análisis puede fallar sin que eso invalide el
                // documento ya subido. Lo que cambia es que ahora reintenta
                // hasta TrabajoAnalisisDocumento.MaximoIntentos veces antes
                // de darlo por perdido, en vez de una sola línea de log.
                logger.LogError(
                    "Falló el análisis {Tipo} del trabajo {TrabajoId} (documento {DocumentoId}, Tenant propietario {TenantId}, intento {Intento}). {Diagnostico}",
                    trabajo.Tipo, trabajo.Id, trabajo.DocumentoId, tenantId, trabajo.Intentos + 1, DiagnosticoExcepcion.Describir(ex));

                seguimiento.RegistrarFallo(trabajo, ex);
            }

            if (!sinTurno)
                _sinTurno.Remove(trabajo.Id);

            if (cerrado is null)
            {
                await AvisarSiCorrespondeAsync(ambito.ServiceProvider, trabajo, stoppingToken);
                cerrado = await CerrarIntentoAsync(ambito.ServiceProvider, trabajo, tenantId, stoppingToken);
            }

            // "Documentos procesados/hora" del plan (Horizonte 2.3): un
            // documento cuenta aquí, no al subirlo — es el momento en que el
            // análisis IA terminó de verdad, con éxito, y quedó guardado.
            if (cerrado.Value && trabajo.Estado == EstadoTrabajoAnalisisDocumento.Completado)
                Observabilidad.DocumentosProcesados.Add(1, new KeyValuePair<string, object?>("Tipo", trabajo.Tipo.ToString()));

            // El siguiente esperaría el mismo turno: con el lote entero, este Tenant tendría parados a los demás varios minutos.
            if (sinTurno)
                return true;
        }

        return procesadosEnEsteTick > 0;
    }

    /// <summary>
    /// Guarda el desenlace solo si el trabajo sigue reclamado por este mismo
    /// intento. Quien pierde el liderazgo y se queda suspendido más de
    /// <see cref="UmbralEstancado"/> puede volver cuando otra réplica ya
    /// recuperó el trabajo: entonces el desenlace es de ella, y aquí no se
    /// guarda ni el estado ni la campana, que van en la misma transacción.
    /// Lo detectan los testigos de concurrencia de
    /// <c>TrabajoAnalisisDocumentoConfiguration</c>.
    /// </summary>
    private async Task<bool> CerrarIntentoAsync(
        IServiceProvider servicios, TrabajoAnalisisDocumento trabajo, Guid tenantId, CancellationToken cancellationToken)
    {
        try
        {
            await servicios.GetRequiredService<IUnitOfWork>().SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateConcurrencyException ex) when (ex.Entries.Any(e => ReferenceEquals(e.Entity, trabajo)))
        {
            logger.LogWarning(
                "El trabajo {TrabajoId} (documento {DocumentoId}, tenant {TenantId}) ya no consta reclamado por este intento. Se conserva el desenlace que hubiera en la fila.",
                trabajo.Id, trabajo.DocumentoId, tenantId);
            return false;
        }
    }

    private async Task RecuperarEstancadosAsync(Guid tenantId, CancellationToken stoppingToken)
    {
        using var ambito = ambitoFactory.CreateScope();
        using var _ = AmbitoTenantExplicito.Establecer(tenantId);

        var repositorio = ambito.ServiceProvider.GetRequiredService<ITrabajoAnalisisDocumentoRepository>();
        var estancados = await repositorio.ObtenerEstancadosAsync(UmbralEstancado, stoppingToken);
        if (estancados.Count == 0) return;

        var ahora = DateTime.UtcNow;
        foreach (var trabajo in estancados)
        {
            logger.LogWarning(
                "Trabajo {TrabajoId} (documento {DocumentoId}, tenant {TenantId}) llevaba más de {Umbral} en \"Procesando\" — se recupera.",
                trabajo.Id, trabajo.DocumentoId, tenantId, UmbralEstancado);
            trabajo.RecuperarSiEstancado(UmbralEstancado, ahora);
            await AvisarSiCorrespondeAsync(ambito.ServiceProvider, trabajo, stoppingToken);
        }

        await ambito.ServiceProvider.GetRequiredService<IUnitOfWork>().SaveChangesAsync(stoppingToken);
    }

    /// <summary>
    /// Devuelve el motivo de descarte cuando el análisis no se hizo o llegó
    /// tarde, y <c>null</c> cuando se hizo. La validación de firma digital
    /// aún no distingue sus omisiones: siempre devuelve <c>null</c>.
    /// </summary>
    private static async Task<string?> EjecutarAnalisisAsync(
        IServiceProvider servicios, TrabajoAnalisisDocumento trabajo, CancellationToken cancellationToken)
    {
        switch (trabajo.Tipo)
        {
            case TipoAnalisisDocumento.VerificacionIa:
                return await servicios.GetRequiredService<IVerificacionIaDocumentoService>()
                    .ProcesarDocumentoAsync(EncargoVerificacionIa.De(trabajo), cancellationToken);

            case TipoAnalisisDocumento.DeteccionTrabajadores:
                return await servicios.GetRequiredService<IDeteccionTrabajadoresService>()
                    .ProcesarDocumentoAsync(trabajo.DocumentoId, cancellationToken);

            case TipoAnalisisDocumento.VerificacionFirmaDigital:
                await servicios.GetRequiredService<IValidacionDocumentoOficialService>()
                    .ProcesarDocumentoAsync(trabajo.DocumentoId, cancellationToken);
                return null;

            // Sin esta rama, un valor de Tipo que no case con ninguno de los
            // anteriores —un enum nuevo cuyo case se olvidó al añadirlo, o un
            // valor corrupto en base de datos— salía del switch en silencio y
            // el llamador ejecutaba MarcarCompletado() acto seguido: el
            // trabajo quedaba "Completado" sin que se hubiera analizado nada,
            // y el usuario recibía la campana de "ya está revisado". El mismo
            // engaño que D3 cerró para los fallos de proveedor, por otra
            // puerta.
            //
            // Definitivo, no reintentable: añadir un case es un cambio de
            // código, así que tres intentos más darían exactamente el mismo
            // resultado — ver el trato de NotSupportedException en
            // SeguimientoReintentosAnalisisIa.
            default:
                throw new NotSupportedException(
                    $"El tipo de análisis {trabajo.Tipo} no tiene ejecución asociada en {nameof(EjecutarAnalisisAsync)}.");
        }
    }

    /// <summary>
    /// La campana, no un correo: el usuario que acaba de subir el documento
    /// suele seguir en la aplicación, y <see cref="NotificacionUsuario"/>
    /// sobrevive a recargas y a cerrar sesión, así que tampoco se pierde si
    /// no lo está.
    ///
    /// Dos desenlaces avisan, y con mensajes distintos a propósito (D3): al
    /// completar con éxito, que ya está revisado; al agotar
    /// <see cref="TrabajoAnalisisDocumento.MaximoIntentos"/> (o al fallar de
    /// forma definitiva) sin conseguirlo, que la verificación no está
    /// disponible — nunca el primer mensaje para el segundo caso, que es
    /// justo la mentira que este aviso tenía antes. El texto del segundo
    /// caso (decisión del propietario del producto) separa a propósito dos
    /// hechos que el usuario podría confundir: el Documento SÍ se guardó —
    /// eso no falló — lo que no está disponible es la verificación
    /// automática. Dejarlo ambiguo empuja al usuario a volver a subir el
    /// documento por si acaso, creyendo que se perdió. Mientras quedan
    /// reintentos (Estado vuelve a Pendiente) no se avisa nada todavía: es
    /// un fallo transitorio que el propio sondeo va a reintentar en
    /// segundos, no algo que el usuario tenga que atender ya.
    /// </summary>
    private async Task AvisarSiCorrespondeAsync(
        IServiceProvider servicios, TrabajoAnalisisDocumento trabajo, CancellationToken cancellationToken)
    {
        if (trabajo.UsuarioSolicitanteId is not { } usuarioId) return;

        var aviso = trabajo.Estado switch
        {
            EstadoTrabajoAnalisisDocumento.Completado => ObtenerAvisoCompletado(trabajo.Tipo),
            EstadoTrabajoAnalisisDocumento.Fallido => ObtenerAvisoFallido(trabajo.Tipo),
            _ => default((string Titulo, string Mensaje, string UrlAccion, string TextoAccion)?),
        };

        if (aviso is not { } valores) return;

        // La pantalla con las propuestas y donde se puede volver a pedir. Si no se sabe la Empresa, queda el enlace general.
        if (trabajo.Tipo == TipoAnalisisDocumento.DeteccionTrabajadores
            && await EmpresaDelDocumentoAsync(servicios, trabajo, cancellationToken) is { } empresaId)
            valores = valores with { UrlAccion = $"/empresas/{empresaId}/deteccion-trabajadores", TextoAccion = "Ver detección" };

        servicios.GetRequiredService<INotificacionUsuarioRepository>()
            .Agregar(new NotificacionUsuario(usuarioId, valores.Titulo, valores.Mensaje, valores.UrlAccion, valores.TextoAccion));
    }

    /// <summary>Solo decide el enlace del aviso: un fallo aquí no puede impedir que se guarde el desenlace del análisis.</summary>
    private async Task<Guid?> EmpresaDelDocumentoAsync(
        IServiceProvider servicios, TrabajoAnalisisDocumento trabajo, CancellationToken cancellationToken)
    {
        try
        {
            return await servicios.GetRequiredService<IDocumentosQueryContext>().Documentos
                .Where(d => d.Id == trabajo.DocumentoId).Select(d => d.EmpresaId).FirstOrDefaultAsync(cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(
                "No se pudo leer la Empresa del documento {DocumentoId}: el aviso del trabajo {TrabajoId} lleva el enlace general. {Diagnostico}",
                trabajo.DocumentoId, trabajo.Id, DiagnosticoExcepcion.Describir(ex));
            return null;
        }
    }

    // Con tres tipos, los ternarios originales ya no escalaban.
    private static (string Titulo, string Mensaje, string UrlAccion, string TextoAccion) ObtenerAvisoCompletado(TipoAnalisisDocumento tipo) => tipo switch
    {
        TipoAnalisisDocumento.VerificacionIa => (
            "Verificación automática terminada",
            "Ya está revisado el documento que subiste. Comprueba el resultado por si necesita tu confirmación.",
            "/documentos/revision-ia", "Ver revisión"),
        TipoAnalisisDocumento.DeteccionTrabajadores => (
            "Detección de personal terminada",
            "Ya se ha analizado el listado en busca de altas y bajas de personal.",
            "/trabajadores", "Ver trabajadores"),
        _ => (
            "Validación de documento oficial terminada",
            "Ha terminado la comprobación automática del documento que subiste. Mira el resultado por si hay que revisarlo a mano.",
            "/documentos", "Ver documentos"),
    };

    private static (string Titulo, string Mensaje, string UrlAccion, string TextoAccion) ObtenerAvisoFallido(TipoAnalisisDocumento tipo) => tipo switch
    {
        TipoAnalisisDocumento.VerificacionIa => (
            "Verificación automática no disponible",
            "El documento se guardó correctamente. No hemos podido revisarlo por IA — compruébalo tú manualmente.",
            "/documentos", "Ver documentos"),
        TipoAnalisisDocumento.DeteccionTrabajadores => (
            "Detección de personal no disponible",
            "El documento se guardó correctamente. No hemos podido analizarlo automáticamente en busca de altas y bajas de personal — revísalo tú manualmente.",
            "/trabajadores", "Ver trabajadores"),
        _ => (
            "Validación de documento oficial no disponible",
            "El documento se guardó correctamente. No hemos podido verificar automáticamente su firma digital — revísalo tú manualmente.",
            "/documentos", "Ver documentos"),
    };
}
