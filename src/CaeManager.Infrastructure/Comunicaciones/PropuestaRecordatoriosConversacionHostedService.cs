using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Tenants;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Infrastructure.Coordinacion;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CaeManager.Infrastructure.Comunicaciones;

/// <summary>
/// Propone un recordatorio en cada conversación de correo que lleva
/// <see cref="PropuestaRecordatorioConversacion.DiasLaborablesDeEspera"/> días laborables en
/// <see cref="EstadoConversacion.EsperandoRespuestaExterna"/> (decisión de producto del 2026-10-17). <b>Solo propone</b>: no
/// envía nada; el Gestor CAE aprueba o descarta en la pantalla de Comunicaciones. Y descarta solas las propuestas Pendientes
/// cuya espera ya terminó (llegó la respuesta, o alguien cambió el estado).
///
/// <para>
/// <b>Calendario.</b> Los días laborables son los del calendario del Operador CAE que opera la conversación
/// (<see cref="PlazosConversacionService.ObtenerCalendarioAsync"/>, el mismo que el SLA). Si el Operador CAE no se puede
/// resolver, se usa el calendario por defecto, sin festivos: la espera no se queda sin proponer por eso.
/// </para>
///
/// <para>
/// <b>Un Tenant propietario cada vez</b>, con el mismo mecanismo que <see cref="CierreConversacionesResueltasHostedService"/>:
/// recorre todos los Tenants (también los suspendidos) y abre un <see cref="AmbitoTenantExplicito"/> y un <c>CreateScope()</c>
/// por cada uno. La conexión es <c>cae_app_runtime</c> y la RLS de <c>Conversaciones</c> y
/// <c>PropuestasRecordatorioConversacion</c> solo deja ver y escribir las filas de ese Tenant. Auditado como Sistema. Envuelto
/// en elección de líder: dos réplicas proponiendo a la vez chocarían contra el índice único de la espera.
/// </para>
///
/// <para>
/// <b>Una Conversación cada vez, con la versión que se leyó.</b> Entre leer y guardar pasan consultas, y mientras tanto puede
/// llegar otro mensaje, cambiar el estado o asignarse otro Cliente empresarial, con otro Operador CAE y otro calendario. Cada
/// propuesta y cada descarte se guardan aparte, comparando esa versión sin renovarla
/// (<see cref="IConversacionRepository.ExigirMismaVersionAlGuardar"/>, igual que los Commands del recordatorio). Si cambió, no se
/// guarda nada de esa Conversación, se sigue con las demás y el pase siguiente la vuelve a evaluar.
/// </para>
///
/// <para>
/// <b>Por lotes.</b> Cada guardado recorre todo lo que el contexto tiene rastreado, así que rastrear el Tenant entero costaría
/// el cuadrado de sus Conversaciones. Se leen primero los Id y después cada lote de <see cref="ElementosPorLote"/>, y el
/// contexto se vacía al terminarlo. Con los Id fijados al empezar, lo ya tratado puede salir del filtro sin que se salte ni se
/// repita nada.
/// </para>
/// </summary>
public class PropuestaRecordatoriosConversacionHostedService(
    IServiceScopeFactory ambitoFactory,
    IEleccionLiderService eleccionLider,
    ILogger<PropuestaRecordatoriosConversacionHostedService> logger)
    : BackgroundService
{
    /// <summary>Una hora: el plazo se mide en días laborables, así que la propuesta llega como mucho una hora tarde.</summary>
    private static readonly TimeSpan IntervaloSondeo = TimeSpan.FromHours(1);

    /// <summary>Cuántas propuestas o Conversaciones se leen, se deciden y se guardan antes de vaciar el contexto.</summary>
    internal const int ElementosPorLote = 100;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var ambitoActor = AmbitoActorAuditoria.EstablecerSistema();

        using var temporizador = new PeriodicTimer(IntervaloSondeo);

        await EjecutarCicloAsync(stoppingToken);

        while (await temporizador.WaitForNextTickAsync(stoppingToken))
            await EjecutarCicloAsync(stoppingToken);
    }

    private async Task EjecutarCicloAsync(CancellationToken stoppingToken)
    {
        try
        {
            await eleccionLider.IntentarEjecutarComoLiderAsync(
                "propuesta-recordatorios-conversacion", ProcesarAsync, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            logger.LogError(
                "Falló un ciclo de propuesta de recordatorios de conversación. {Diagnostico}",
                DiagnosticoExcepcion.Describir(ex));
        }
    }

    /// <summary>
    /// Un ciclo sobre todos los Tenants, uno a uno. Interno para que un test bajo <c>cae_app_runtime</c> ejercite este mismo
    /// camino, interceptores incluidos, sin depender de la elección de líder ni del temporizador.
    /// </summary>
    internal async Task ProcesarAsync(CancellationToken stoppingToken) =>
        await ProcesarAsync(DateTime.UtcNow, stoppingToken);

    internal async Task ProcesarAsync(DateTime ahoraUtc, CancellationToken stoppingToken)
    {
        // Se repite en la entrada de cada ciclo, además de en ExecuteAsync, para que quien llame a este método sin pasar
        // por ExecuteAsync observe también el actor Sistema.
        using var ambitoActor = AmbitoActorAuditoria.EstablecerSistema();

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

            // Aislado por Tenant: un fallo en uno no deja sin proponer las del resto; se reintenta en el pase siguiente.
            try
            {
                await ProcesarTenantPropietarioAsync(tenantId, ahoraUtc, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(
                    "Falló la propuesta de recordatorios del Tenant propietario {TenantId}; se continúa con el resto. {Diagnostico}",
                    tenantId, DiagnosticoExcepcion.Describir(ex));
            }
        }
    }

    private async Task ProcesarTenantPropietarioAsync(Guid tenantId, DateTime ahoraUtc, CancellationToken stoppingToken)
    {
        using var _ = AmbitoTenantExplicito.Establecer(tenantId);
        using var ambito = ambitoFactory.CreateScope();
        var dbContext = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var conversaciones = ambito.ServiceProvider.GetRequiredService<IConversacionRepository>();
        var plazos = ambito.ServiceProvider.GetRequiredService<PlazosConversacionService>();

        // Los descartes se guardan antes de proponer: si la conversación salió de la espera y volvió a entrar, la
        // Pendiente vieja tiene que dejar de serlo antes de insertar la nueva, o el índice único parcial de Pendiente
        // por conversación rechazaría la nueva.
        var (descartadas, aplazadas) = await DescartarLasQueYaNoAplicanAsync(dbContext, conversaciones, ahoraUtc, stoppingToken);

        // Dos días laborables nunca son menos de dos naturales: el filtro grueso va en SQL y el fino, con el calendario.
        // Con buzón conectado, el envío sale por /reply sobre el último entrante de correo del hilo
        // (ResponderConversacionCommand): un hilo que abrió el propio Gestor CAE y nadie ha contestado aún por correo no
        // tiene a qué responder, aunque se le haya vinculado una conversación de WhatsApp, y proponer allí un recordatorio
        // dejaría una tarjeta imposible de aprobar. La definición es la del envío: RecordatoriosPropuestosPendientes.
        // Una Pendiente de otra espera solo queda si su descarte se aplazó: la nueva espera al pase que la descarte, porque
        // el índice único no admite dos.
        var limiteGrueso = ahoraUtc.AddDays(-PropuestaRecordatorioConversacion.DiasLaborablesDeEspera);
        var candidatas = dbContext.Conversaciones
            .Where(c => c.Estado == EstadoConversacion.EsperandoRespuestaExterna
                        && c.Canal == CanalConversacion.Correo
                        && c.EstadoDesdeUtc <= limiteGrueso
                        && !dbContext.PropuestasRecordatorioConversacion.Any(
                            p => p.ConversacionId == c.Id
                                 && (p.EsperaDesdeUtc == c.EstadoDesdeUtc || p.Estado == EstadoPropuestaRecordatorio.Pendiente
                                     || p.Estado == EstadoPropuestaRecordatorio.Reservada)))
            .ConAQuienResponder(dbContext.Mensajes);

        var propuestas = 0;
        var ids = await candidatas.Select(c => c.Id).ToListAsync(stoppingToken);
        foreach (var lote in ids.Chunk(ElementosPorLote))
        {
            // Con el filtro otra vez: se decide con esta lectura, cuya versión es la que se compara al guardar.
            foreach (var conversacion in await candidatas.Where(c => lote.Contains(c.Id)).ToListAsync(stoppingToken))
            {
                var calendario = await plazos.ObtenerCalendarioAsync(conversacion, stoppingToken)
                                 ?? new CalendarioLaboralOperadorCae([]);
                if (PropuestaRecordatorioConversacion.ProponerSiCorresponde(conversacion, ahoraUtc, calendario) is not { } propuesta)
                    continue;

                dbContext.PropuestasRecordatorioConversacion.Add(propuesta);
                conversaciones.ExigirMismaVersionAlGuardar(conversacion);
                if (await GuardarSiNadieLaCambioAsync(dbContext, stoppingToken))
                    propuestas++;
                else
                    aplazadas++;
            }

            dbContext.ChangeTracker.Clear();
        }

        if (propuestas == 0 && descartadas == 0 && aplazadas == 0)
            return;

        logger.LogInformation(
            "Recordatorios de conversación: {Propuestas} propuestos, {Descartadas} descartados y {Aplazadas} aplazados al pase siguiente porque los datos cambiaron antes de guardar, en el Tenant propietario {TenantId}.",
            propuestas, descartadas, aplazadas, tenantId);
    }

    /// <summary>
    /// Recupera la misma propuesta si caducó su reserva y sigue la espera. Nunca envía un correo.
    /// Las propuestas Pendientes cuya conversación ya no está en la misma espera (o ya no existe) se descartan y se guardan una
    /// a una: la respuesta llegó, o alguien cambió el estado. Devuelve cuántas se guardaron y cuántas quedan para el pase siguiente.
    /// </summary>
    private static async Task<(int Descartadas, int Aplazadas)> DescartarLasQueYaNoAplicanAsync(
        CaeManagerDbContext dbContext, IConversacionRepository conversaciones, DateTime ahoraUtc, CancellationToken stoppingToken)
    {
        // Tras un intervalo de sondeo sin llegar a la puerta de entrega, la reserva se puede recuperar.
        // Las Aprobadas, incluidas las antiguas, pudieron salir y nunca se vuelven a ofrecer por antigüedad.
        var limiteReserva = ahoraUtc - IntervaloSondeo;
        var pendientes = dbContext.PropuestasRecordatorioConversacion
            .Where(p => p.Estado == EstadoPropuestaRecordatorio.Pendiente ||
                (p.Estado == EstadoPropuestaRecordatorio.Reservada && p.ResueltaEnUtc <= limiteReserva));

        var descartadas = 0;
        var aplazadas = 0;
        var ids = await pendientes.Select(p => p.Id).ToListAsync(stoppingToken);
        foreach (var lote in ids.Chunk(ElementosPorLote))
        {
            var propuestas = await pendientes.Where(p => lote.Contains(p.Id)).ToListAsync(stoppingToken);
            var conversacionIds = propuestas.Select(p => p.ConversacionId).Distinct().ToList();
            var porId = await dbContext.Conversaciones
                .Where(c => conversacionIds.Contains(c.Id))
                .ToDictionaryAsync(c => c.Id, stoppingToken);

            foreach (var propuesta in propuestas)
            {
                var conversacion = porId.GetValueOrDefault(propuesta.ConversacionId);
                var vigente = conversacion is not null && propuesta.SigueVigentePara(conversacion);
                if (propuesta.Estado == EstadoPropuestaRecordatorio.Reservada)
                    propuesta.LiberarTrasEnvioFallido();
                else if (vigente)
                    continue;

                if (!vigente && propuesta.Descartar(ahoraUtc).EsFallido)
                    continue;

                // Si la conversación ya no existe, no hay versión que comparar.
                if (conversacion is not null)
                    conversaciones.ExigirMismaVersionAlGuardar(conversacion);
                if (!await GuardarSiNadieLaCambioAsync(dbContext, stoppingToken))
                    aplazadas++;
                else if (!vigente)
                    descartadas++;
            }

            // También para la fase de propuestas, que vuelve a leer: EF no reemplazaría los valores de lo ya rastreado.
            dbContext.ChangeTracker.Clear();
        }

        return (descartadas, aplazadas);
    }

    /// <summary>
    /// Guarda lo pendiente, que es de una sola Conversación. False si otra persona o la ingesta la cambió desde que se leyó, o si
    /// alguien resolvió antes la propuesta: no se guarda nada de ella, y <see cref="CaeManagerDbContext"/> ya ha soltado lo
    /// pendiente al fallar, así que el guardado siguiente no lo arrastra. Cualquier otro fallo sigue siendo del Tenant entero.
    /// </summary>
    private static async Task<bool> GuardarSiNadieLaCambioAsync(CaeManagerDbContext dbContext, CancellationToken stoppingToken)
    {
        try
        {
            await dbContext.SaveChangesAsync(stoppingToken);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            return false;
        }
    }
}
