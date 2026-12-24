using CaeManager.Application.Common;
using CaeManager.Application.Tenants;
using CaeManager.Domain.Common;
using CaeManager.Domain.Operaciones;
using CaeManager.Infrastructure.Coordinacion;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CaeManager.Infrastructure.Operaciones;

/// <summary>
/// Cierra las asignaciones operativas cuya vigencia ya pasó, y activa las
/// programadas cuya vigencia ya empezó.
///
/// <b>No es una comodidad, es un requisito del esquema.</b> Los índices únicos
/// parciales que garantizan "un solo responsable vigente" filtran por
/// <c>Estado = 'Vigente'</c>, no por fechas: una asignación vigente con
/// <c>VigenciaHasta</c> ya pasada seguiría ocupando su hueco e impediría dar de
/// alta a su sustituta con un 23505. El mecanismo anterior no tenía este
/// problema porque evaluaba la caducidad en cada consulta en vez de guardarla
/// en una columna de estado; al pasar a estado explícito, alguien tiene que
/// moverlo.
///
/// Envuelto en elección de líder, igual que el resto de jobs: dos réplicas
/// cerrando la misma fila a la vez es justo lo que el token de concurrencia
/// convertiría en excepción.
///
/// <b>Un Tenant propietario cada vez.</b> Estas dos tablas son catálogo global
/// —cada fila enlaza un Tenant propietario con un Tenant operador—, pero el job
/// conecta como <c>cae_app_runtime</c>, no como propietario de la base, y la
/// política RLS <c>posicion_en_la_asignacion</c> le ata: sin ámbito de tenant
/// vería cero filas (así estuvo hasta 2026-09-23). Se recorren los Tenants y se
/// abre un <see cref="AmbitoTenantExplicito"/> por cada uno, igual que el resto
/// de jobs por Tenant; nunca una identidad que se salte la RLS.
/// </summary>
public class ExpiracionAsignacionesHostedService(
    IServiceScopeFactory ambitoFactory,
    IEleccionLiderService eleccionLider,
    ILogger<ExpiracionAsignacionesHostedService> logger,
    TimeProvider? reloj = null)
    : BackgroundService
{
    private readonly TimeProvider _reloj = reloj ?? TimeProvider.System;

    /// <summary>
    /// Espera máxima entre dos ciclos. La vigencia de una asignación se fija en días, así que
    /// no hace falta más resolución que esta y el cambio de día de Madrid
    /// (<see cref="EsperaHastaLaSiguienteComprobacion"/>); menos convertiría en ruido un trabajo
    /// que casi siempre no encuentra nada.
    /// </summary>
    public static readonly TimeSpan IntervaloMaximo = TimeSpan.FromHours(1);

    /// <summary>Margen tras la medianoche de Madrid, para que el ciclo caiga ya en el día nuevo.</summary>
    public static readonly TimeSpan MargenTrasMedianoche = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Cuánto esperar desde <paramref name="ahora"/> hasta el ciclo siguiente: hasta el primer segundo del día
    /// siguiente de Madrid, o <see cref="IntervaloMaximo"/> si llega antes. Un apoyo de cartera acaba a la
    /// medianoche de Madrid de su último día (<c>VigenciaDeApoyo</c>), y se cierra entonces, no en el ciclo
    /// horario siguiente.
    /// </summary>
    public static TimeSpan EsperaHastaLaSiguienteComprobacion(DateTimeOffset ahora)
    {
        var medianoche = new DateTimeOffset(DiaDeNegocio.InicioEnUtc(DiaDeNegocio.De(ahora).AddDays(1)), TimeSpan.Zero);
        var hastaMedianoche = medianoche - ahora + MargenTrasMedianoche;
        var espera = hastaMedianoche < IntervaloMaximo ? hastaMedianoche : IntervaloMaximo;
        return espera < MargenTrasMedianoche ? MargenTrasMedianoche : espera;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // P41c: todo lo que haga este servicio de fondo lo hace la propia
        // plataforma, y la auditoría lo conserva como tal. Se declara aquí, en el
        // punto de entrada, y no alrededor de cada guardado: así ningún camino
        // interno —ni uno añadido después— se queda fuera por olvido.
        using var ambitoActor = AmbitoActorAuditoria.EstablecerSistema();

        while (!stoppingToken.IsCancellationRequested)
        {
            var diaDelCiclo = DiaDeNegocio.Hoy(_reloj);
            await EjecutarCicloAsync(stoppingToken);

            // Un ciclo que empezó antes de medianoche y acabó después no vio lo que venció con el día.
            if (DiaDeNegocio.Hoy(_reloj) != diaDelCiclo)
                continue;

            await Task.Delay(EsperaHastaLaSiguienteComprobacion(_reloj.GetUtcNow()), _reloj, stoppingToken);
        }
    }

    private async Task EjecutarCicloAsync(CancellationToken stoppingToken)
    {
        try
        {
            await eleccionLider.IntentarEjecutarComoLiderAsync(
                "expiracion-asignaciones-operativas", ProcesarAsync, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            logger.LogError(
                "Falló un ciclo de expiración de asignaciones operativas. {CodigoError} {Diagnostico}",
                "ExpiracionAsignaciones.CicloFallido", DiagnosticoExcepcion.Describir(ex));
        }
    }

    /// <summary>
    /// Un ciclo sobre todos los Tenants, uno a uno. Interno para que el test bajo
    /// <c>cae_app_runtime</c> ejercite exactamente este camino, interceptor
    /// incluido, sin depender de la elección de líder ni del temporizador.
    ///
    /// Todos los Tenants, no solo los activos: la vigencia de una asignación no
    /// deja de correr porque su Tenant propietario esté suspendido, y el job
    /// original —que leía el catálogo entero— tampoco distinguía estados.
    /// </summary>
    internal async Task ProcesarAsync(CancellationToken stoppingToken)
    {
        List<Guid> tenants;
        using (var ambito = ambitoFactory.CreateScope())
        {
            tenants = await ambito.ServiceProvider.GetRequiredService<ITenantsQueryContext>()
                .Tenants.Select(t => t.Id)
                .ToListAsync(stoppingToken);
        }

        foreach (var tenantId in tenants)
        {
            stoppingToken.ThrowIfCancellationRequested();

            // Aislado por Tenant, igual que el resto de jobs por Tenant: un fallo
            // en uno no deja sin expirar al resto en este ciclo.
            try
            {
                await ProcesarTenantPropietarioAsync(tenantId, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(
                    "Falló la expiración de asignaciones del Tenant propietario {TenantId}; se continúa con el resto. {Diagnostico}",
                    tenantId, DiagnosticoExcepcion.Describir(ex));
            }
        }
    }

    /// <summary>
    /// Un pase con <c>app.tenant_id</c> = el Tenant propietario, vía
    /// <see cref="AmbitoTenantExplicito"/>. La política
    /// <c>posicion_en_la_asignacion</c> deja ver y escribir sus filas, y ninguna
    /// otra.
    ///
    /// <c>app.tenant_origen_id</c> se queda vacío a propósito (no hay usuario):
    /// si se fijara al mismo Tenant, el pase vería también las asignaciones que
    /// ese Tenant <i>opera</i> como Operador CAE externo sobre otros Tenants
    /// propietarios, y al cerrarlas chocaría contra el <c>WITH CHECK</c>
    /// (42501). No hace falta: cada fila tiene un solo Tenant propietario, así
    /// que el pase de ese propietario la alcanza — también la cartera de un
    /// Operador CAE externo, que comparte propietario con su operación por la
    /// FK compuesta.
    /// </summary>
    private async Task ProcesarTenantPropietarioAsync(Guid tenantId, CancellationToken stoppingToken)
    {
        using var _ = AmbitoTenantExplicito.Establecer(tenantId);
        using var ambito = ambitoFactory.CreateScope();
        var dbContext = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();

        await ProcesarParaPruebasAsync(dbContext, logger, stoppingToken);
    }

    /// <summary>
    /// Un pase sobre un contexto dado: ve lo que la conexión de ese contexto
    /// deja ver. En producción, las filas de un Tenant propietario (ver
    /// <see cref="ProcesarTenantPropietarioAsync"/>); en los tests que lo llaman
    /// con un contexto de propietario de la base, el catálogo entero — que
    /// ejercita la lógica, no la RLS (esa la cubre
    /// <c>ExpiracionAsignacionesBajoRlsTests</c>). Existe para que los tests
    /// puedan ejercitar la lógica —en particular la revalidación al activar una
    /// programada, que es donde vive el riesgo— sin levantar el servicio de
    /// fondo ni depender de la elección de líder.
    /// </summary>
    public static async Task ProcesarParaPruebasAsync(
        CaeManagerDbContext dbContext, ILogger logger, CancellationToken stoppingToken)
    {
        var ahora = DateTime.UtcNow;

        // Orden deliberado: primero cerrar y guardar, después activar. Los
        // índices únicos parciales no son diferibles, así que activar una
        // programada antes de cerrar a la vigente que sustituye chocaría contra
        // el índice dentro de la misma transacción. Dos guardados ordenados lo
        // evitan sin necesidad de tocar el esquema.
        //
        // Un pase por servicio y Outbound primero (B-02a, sexta revisión de Codex): un conflicto de versión en
        // una Inbound que alguien cambia a la vez no deshace el cierre de las Outbound ni el borrado de su fila
        // heredada. Cada asignación cae en un solo pase —la cartera, por el servicio de su operación—, así que la
        // partición no deja nada fuera ni lo cierra dos veces.
        //
        // Dentro del pase, el cierre va por unidades, cada una en su propia transacción (CerrarExpiradasAsync):
        // el mismo conflicto en una asignación tampoco deshace el cierre de las demás de su servicio.
        //
        // Solo se activan las programadas de un servicio cuyo cierre se confirmó entero: con un cierre
        // caído, una operación vencida seguiría figurando vigente y la activación de sus carteras
        // la tomaría por viva. Y cada servicio activa justo después de su propio cierre, no al final
        // de todos (medio previo de la PR #2215): antes la activación de Outbound esperaba al cierre
        // de Inbound, y un pase Inbound lento, en reintentos o cancelado la retrasaba o la dejaba
        // para otro ciclo. Ningún índice único cruza servicios, así que activar Outbound antes de
        // cerrar Inbound no choca con nada.
        var fallos = new List<Exception>();
        var cerradas = 0;
        var activadas = 0;
        foreach (var deOutbound in PasesPorServicio)
        {
            var fallosAntesDelPase = fallos.Count;
            cerradas += await CerrarExpiradasAsync(dbContext, ahora, deOutbound, fallos, stoppingToken);
            if (fallos.Count > fallosAntesDelPase)
                continue;

            try
            {
                activadas += await ActivarProgramadasAsync(dbContext, ahora, deOutbound, logger, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                dbContext.ChangeTracker.Clear();
                fallos.Add(ex);
            }
        }

        if (cerradas > 0 || activadas > 0)
            logger.LogInformation(
                "Expiración de asignaciones operativas: {Cerradas} cerradas, {Activadas} activadas.", cerradas, activadas);

        if (fallos.Count > 0)
            throw new AggregateException("Falló al menos un pase de expiración de asignaciones operativas.", fallos);
    }

    /// <summary>
    /// Los pases del ciclo, uno por servicio y en orden: <c>true</c> es el de <see cref="CatalogoIncorporacionCartera.Servicio"/>
    /// (Outbound), <c>false</c> el de cualquier otro servicio. Outbound va primero: es el que retira filas
    /// heredadas, que autorizan el Tenant por sí solas.
    /// </summary>
    private static readonly bool[] PasesPorServicio = [true, false];

    /// <summary>
    /// Las Asignaciones de Operación de un pase: las de <see cref="CatalogoIncorporacionCartera.Servicio"/>
    /// o las de cualquier otro. Una cartera pertenece al pase de su operación.
    /// </summary>
    private static IQueryable<AsignacionOperacion> OperacionesDelPase(CaeManagerDbContext dbContext, bool deOutbound) =>
        deOutbound
            ? dbContext.AsignacionesOperacion.Where(o => o.Servicio == CatalogoIncorporacionCartera.Servicio)
            : dbContext.AsignacionesOperacion.Where(o => o.Servicio != CatalogoIncorporacionCartera.Servicio);

    /// <summary>
    /// Cierra lo vencido de un servicio por unidades, cada una en su propia transacción: una operación vencida con
    /// todas sus carteras vigentes, o una cartera vencida cuya operación sigue viva. Lo que falla en una unidad se
    /// añade a <paramref name="fallos"/> y no deshace ni impide las demás; la que falló sigue vencida y se vuelve a
    /// intentar en el ciclo siguiente. Una operación y sus carteras van juntas porque una cartera vigente bajo una
    /// operación cerrada concedería acceso sin nada que lo ampare.
    ///
    /// <see cref="TransaccionDeComando"/> abre cada transacción dentro de la estrategia de reintentos y se une a la de
    /// fuera si quien llama ya tiene una (solo en pruebas; entonces todo confirma o cae junto). Cada intento lee de
    /// nuevo su unidad: lo que otro cerró o prorrogó entretanto ya no se toca.
    /// </summary>
    private static async Task<int> CerrarExpiradasAsync(
        CaeManagerDbContext dbContext, DateTime ahora, bool deOutbound, List<Exception> fallos,
        CancellationToken stoppingToken)
    {
        var operacionesDelPase = OperacionesDelPase(dbContext, deOutbound);
        var operacionesExpiradas = operacionesDelPase
            .Where(o => o.Estado == EstadoAsignacion.Vigente
                        && o.VigenciaHasta != null && ahora >= o.VigenciaHasta);

        List<(Guid? OperacionId, Guid? CarteraId)> unidades;
        try
        {
            var idsOperaciones = await operacionesExpiradas
                .OrderBy(o => o.VigenciaHasta).ThenBy(o => o.Id)
                .Select(o => o.Id)
                .ToListAsync(stoppingToken);
            var idsCarteras = await dbContext.AsignacionesCartera
                .Where(c => c.Estado == EstadoAsignacion.Vigente
                            && c.VigenciaHasta != null && ahora >= c.VigenciaHasta
                            && operacionesDelPase.Any(o => o.Id == c.AsignacionOperacionId)
                            && !operacionesExpiradas.Any(o => o.Id == c.AsignacionOperacionId))
                .OrderBy(c => c.VigenciaHasta).ThenBy(c => c.Id)
                .Select(c => c.Id)
                .ToListAsync(stoppingToken);
            unidades =
            [
                .. idsOperaciones.Select(id => ((Guid?)id, (Guid?)null)),
                .. idsCarteras.Select(id => ((Guid?)null, (Guid?)id)),
            ];
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            fallos.Add(ex);
            return 0;
        }

        var total = 0;
        foreach (var (operacionId, carteraId) in unidades)
        {
            try
            {
                var deLaUnidad = 0;
                var cierre = await new TransaccionDeComando(dbContext).EjecutarAsync(async ct =>
                {
                    deLaUnidad = 0;
                    var operacion = operacionId is null
                        ? null
                        : await operacionesExpiradas.SingleOrDefaultAsync(o => o.Id == operacionId, ct);

                    // Con la operación vencida caen todas sus carteras. Si se prorrogó tras el listado, solo las que
                    // vencieron por su propia fecha, que el listado de carteras no recogió por colgar de ella.
                    var operacionVencida = operacion is not null;
                    var carteras = await dbContext.AsignacionesCartera
                        .Where(c => c.Estado == EstadoAsignacion.Vigente
                                    && (c.AsignacionOperacionId == operacionId || c.Id == carteraId)
                                    && (operacionVencida || (c.VigenciaHasta != null && ahora >= c.VigenciaHasta)))
                        .ToListAsync(ct);

                    deLaUnidad = await CerrarUnidadAsync(dbContext, operacion, carteras, ahora, deOutbound, ct);
                    return Result.Exito();
                }, stoppingToken);
                if (cierre.EsFallido)
                    throw new InvalidOperationException($"El cierre de asignaciones expiradas falló: {cierre.Error}");
                total += deLaUnidad;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Lo que la unidad caída dejó en memoria no puede colarse en el guardado de la siguiente.
                dbContext.ChangeTracker.Clear();
                fallos.Add(ex);
            }
        }

        return total;
    }

    /// <summary>
    /// Cierra una unidad ya leída (ver <see cref="CerrarExpiradasAsync"/>) y retira las filas heredadas que se quedan
    /// sin cartera que las sostenga. Dentro de la transacción de la unidad. Devuelve cuántas asignaciones cerró.
    /// </summary>
    private static async Task<int> CerrarUnidadAsync(
        CaeManagerDbContext dbContext, AsignacionOperacion? operacion, List<AsignacionCartera> carteras,
        DateTime ahora, bool deOutbound, CancellationToken stoppingToken)
    {
        if (operacion is null && carteras.Count == 0)
            return 0;

        foreach (var cartera in carteras)
            cartera.Cerrar(MotivoCierreAsignacion.Expirada, ahora);

        // Una cartera externa del Tenant entero que se cierra aquí se lleva la fila heredada de Operador
        // Delegado, igual que una retirada: esa fila autoriza el Tenant por sí sola, y sin borrarla la cartera
        // quedaría cerrada y el acceso intacto. Vale tanto para la que caduca por su propia fecha —un apoyo con
        // fecha de fin— como para la que cae en cascada porque expira su operación (B-02a, cuarta revisión de
        // Codex). Las que se cierran aquí aún figuran vigentes en la base y se excluyen por Id. Otra cartera
        // vencida de la misma persona, que se cierra en otra unidad, tampoco sostiene la fila, se haya cerrado ya
        // o no: RetirarFilaHeredadaSiSobraAsync exige que la otra cartera y su operación estén dentro de su
        // vigencia, con el mismo instante.
        //
        // Solo las carteras de Outbound mueven la fila (B-02a): la fila heredada abre Outbound, y
        // una cartera de otro servicio que caduca no puede quitar un acceso de Outbound que no
        // concedió. Por eso solo el pase de Outbound decide filas heredadas: en él todas las
        // carteras cuelgan de una operación Outbound, y en el otro no hay titular que decidir. Que
        // una cartera de otro servicio tampoco la sostenga lo decide RetirarFilaHeredadaSiSobraAsync.
        var cerradas = carteras.Select(c => c.Id).ToList();
        List<(Guid PropietarioTenantId, Guid OperadorTenantId, Guid UsuarioId)> titulares = !deOutbound
            ? []
            : carteras
                .Where(c => c.OperadorTenantId != c.PropietarioTenantId && c.Ambito.EsUniversal)
                .Select(c => (c.PropietarioTenantId, c.OperadorTenantId, c.UsuarioId))
                .Distinct()
                .ToList();

        // Candado exclusivo de cartera de cada titular, en orden de clave y antes de mirar qué otra
        // cartera le queda (revisión puente de la ronda 5 de B-02a). Sin él, este pase y una
        // revocación de la otra cartera del mismo Gestor CAE leerían cada uno la del otro como
        // vigente y los dos conservarían la fila: cartera cerrada y acceso intacto. La revocación
        // toma el mismo candado; quien llega segundo espera al COMMIT del primero y lee su cierre.
        var bloqueo = new BloqueoCarteraUsuario(dbContext);
        foreach (var usuarioId in titulares.Select(t => t.UsuarioId).Distinct().Order())
            await bloqueo.BloquearExclusivoAsync(usuarioId, stoppingToken);

        foreach (var (propietarioTenantId, operadorTenantId, usuarioId) in titulares)
        {
            await CatalogoIncorporacionCartera.RetirarFilaHeredadaSiSobraAsync(
                dbContext, propietarioTenantId, operadorTenantId, usuarioId, cerradas, ahora, stoppingToken);
        }

        operacion?.Cerrar(MotivoCierreAsignacion.Expirada, ahora);
        await dbContext.SaveChangesAsync(stoppingToken);

        return carteras.Count + (operacion is null ? 0 : 1);
    }

    /// <summary>
    /// Activa las programadas cuya vigencia ya empezó, <b>una a una</b>.
    ///
    /// Fila a fila y no en lote porque la activación es donde se re-valida el
    /// solape: el alta solo pudo comprobar contra las vigentes de aquel
    /// momento, y entre medias el reparto ha podido cambiar. Quien choca contra
    /// el índice único parcial se queda como está y se registra; en un único
    /// <c>SaveChanges</c>, un solo choque tumbaría el lote entero y el job
    /// reintentaría cada hora sin avanzar jamás.
    ///
    /// Una cartera no se activa si su operación no está vigente: activarla
    /// concedería acceso sin nada que lo ampare.
    /// </summary>
    private static async Task<int> ActivarProgramadasAsync(
        CaeManagerDbContext dbContext, DateTime ahora, bool deOutbound, ILogger logger, CancellationToken stoppingToken)
    {
        var activadas = 0;
        var operacionesDelPase = OperacionesDelPase(dbContext, deOutbound);

        var operaciones = await operacionesDelPase
            .Where(o => o.Estado == EstadoAsignacion.Programada && o.VigenciaDesde <= ahora)
            .ToListAsync(stoppingToken);

        foreach (var operacion in operaciones)
        {
            operacion.Activar();
            if (await GuardarODejarComoEstabaAsync(dbContext, operacion, logger, stoppingToken))
                activadas++;
        }

        var idsOperacionesVigentes = await operacionesDelPase
            .Where(o => o.Estado == EstadoAsignacion.Vigente)
            .Select(o => o.Id)
            .ToListAsync(stoppingToken);

        var carteras = await dbContext.AsignacionesCartera
            .Where(c => c.Estado == EstadoAsignacion.Programada
                        && c.VigenciaDesde <= ahora
                        && idsOperacionesVigentes.Contains(c.AsignacionOperacionId))
            .ToListAsync(stoppingToken);

        foreach (var cartera in carteras)
        {
            cartera.Activar();
            if (await GuardarODejarComoEstabaAsync(dbContext, cartera, logger, stoppingToken))
                activadas++;
        }

        return activadas;
    }

    /// <summary>
    /// Guarda una activación y, si choca contra alguno de los índices únicos
    /// parciales de "un responsable vigente por ámbito" — todos terminan en
    /// "Vigente" por convención en este esquema (ver la migración
    /// AgregarAsignacionesOperativas: IX_AsignacionesOperacion_RaizVigente,
    /// _ResponsableRelacionVigente, _DelegacionTotalVigente y, en AsignacionesCartera,
    /// IX_AsignacionesCartera_UsuarioUniversalVigente) — deshace el cambio en memoria y deja la
    /// asignación Programada. Es la traducción del error de base de datos a
    /// una decisión de negocio legible: "esta no puede activarse todavía
    /// porque hay otra respondiendo del mismo ámbito".
    ///
    /// Comprobar el nombre de la restricción (auditoría de colas,
    /// 2026-08-30) y no cualquier 23505: sin esto, una violación de unicidad
    /// distinta (que no sea "hay otra vigente") se malinterpretaría igual
    /// como un solape esperado y se ocultaría como advertencia en vez de
    /// propagarse como el error real que sería.
    /// </summary>
    private static async Task<bool> GuardarODejarComoEstabaAsync(
        CaeManagerDbContext dbContext, AsignacionResponsabilidad asignacion, ILogger logger,
        CancellationToken stoppingToken)
    {
        try
        {
            await dbContext.SaveChangesAsync(stoppingToken);
            return true;
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException
        {
            SqlState: "23505"
        } pg && (pg.ConstraintName?.EndsWith("Vigente", StringComparison.Ordinal) ?? false))
        {
            dbContext.Entry(asignacion).State = EntityState.Detached;

            logger.LogWarning(
                "La asignación {AsignacionId} no puede activarse: ya hay otra vigente sobre el mismo ámbito. " +
                "Queda Programada hasta que se resuelva el solape.", asignacion.Id);

            return false;
        }
    }
}
