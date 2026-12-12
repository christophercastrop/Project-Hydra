using CaeManager.Application.Common;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CaeManager.Infrastructure.Persistence.Seed;

/// <summary>
/// Confirma, en nombre del Tenant TCE de la demostración, las asignaciones de Trabajadores a contratos de acceso que sembraron
/// <see cref="InboundDemoSeeder"/> e <see cref="InboundVolumenSeeder"/> (asignaciones confirmables, DECISION_LOG 2026-12-05).
/// Desde la migración <c>AnadeEstadoConfirmacionAsignaciones</c> toda asignación nace pendiente de confirmar y el Tenant TCE
/// solo lee los Documentos de un Trabajador con su asignación Confirmada (C4): sin este paso, la demo no leería ninguno.
///
/// <para>
/// <b>Por qué con bootstrap.</b> Las dos siembras escriben con el contexto de tráfico, y <c>cae_app_runtime</c> no tiene UPDATE
/// sobre <c>Estado</c> ni sobre <c>DecididaEnUtc</c>: el Tenant TEC no puede confirmarse a sí mismo. La confirmación de
/// producción es la función del Tenant TCE, que aún no existe. Se escribe con la identidad de bootstrap, que en Development, CI
/// y el servicio <c>migrador</c> de staging es <c>postgres</c>, como el marcador de <see cref="ParticipanteTecDemoSeeder"/>.
/// </para>
///
/// <para>
/// <b>Lo que acota la excepción.</b> En el arranque, solo en Development y con la clave de una de las dos siembras; en staging,
/// solo por el modo de línea de órdenes de <see cref="InboundDemoAdministrativa"/> (<see cref="ConfirmarAsignacionesSembradasAsync"/>). Solo los
/// Tenants TEC de esas dos siembras, localizados por su nombre y con el marcador de datos de demo, dentro del
/// <see cref="AmbitoTenantExplicito"/> de cada uno; si uno de esos nombres existe sin el marcador, falla sin escribir nada.
/// Solo las asignaciones a un contrato del Tenant TCE de una de las dos siembras, localizado igual. Solo las asignaciones sin
/// retirar y pendientes que llevan la marca de la
/// siembra: fechadas a la medianoche UTC de un día anterior a hoy, que es como las fechan las dos siembras y nunca un Command
/// (usa el instante real). Así una asignación pendiente que se cree a mano en la demo sigue pendiente para el Tenant TCE. Dos
/// columnas, <c>Estado</c> a Confirmada y <c>DecididaEnUtc</c> con la fecha de la asignación; idempotente.
/// </para>
/// </summary>
public static class ConfirmacionAsignacionesDemoSeeder
{
    private static readonly string[] NombresTenantsTec =
    [
        InboundDemoSeeder.NombreTenantMoncayo, InboundDemoSeeder.NombreTenantRibera, InboundDemoSeeder.NombreTenantSomontano,
        InboundVolumenSeeder.NombreTenantTec1, InboundVolumenSeeder.NombreTenantTec2, InboundVolumenSeeder.NombreTenantTec3,
        InboundVolumenSeeder.NombreTenantTec4, InboundVolumenSeeder.NombreTenantTec5, InboundVolumenSeeder.NombreTenantTec6,
        InboundVolumenSeeder.NombreTenantTec7,
    ];

    private static readonly string[] NombresTenantsTce = [InboundDemoSeeder.NombreTenantTce, InboundVolumenSeeder.NombreTenantTce];

    public static async Task SeedAsync(
        CaeManagerDbContext dbContextBootstrap,
        IConfiguration configuration,
        IHostEnvironment entorno,
        ILogger logger,
        CancellationToken cancellationToken = default)
    {
        if (!configuration.GetValue<bool>("DatosPrueba:Activo")
            || !(configuration.GetValue<bool>(InboundDemoSeeder.ClaveConfiguracion) || configuration.GetValue<bool>(InboundVolumenSeeder.ClaveConfiguracion)))
            return;

        if (!entorno.IsDevelopment())
            throw new InvalidOperationException(
                $"La siembra Inbound solo puede activarse en Development (entorno actual: {entorno.EnvironmentName}): " +
                "la confirmación de sus asignaciones se escribe con el rol propietario.");

        await ConfirmarAsignacionesSembradasAsync(dbContextBootstrap, logger, cancellationToken);
    }

    /// <summary>
    /// La confirmación, SIN la guarda de Development: la llaman <see cref="SeedAsync"/>, después de su guarda, y la vía
    /// administrativa <see cref="InboundDemoAdministrativa"/>, solo desde su modo de línea de órdenes y con el contexto de
    /// bootstrap del servicio <c>migrador</c>. Un Tenant de la lista que no exista se salta (la siembra de volumen puede no estar
    /// activa); uno que exista sin el marcador de datos de demo no es de la siembra (podría ser real) y hace fallar la llamada
    /// antes de escribir nada, como en <see cref="ParticipanteTecDemoSeeder"/>. Solo se confirman las asignaciones a un contrato
    /// cuyo Tenant TCE es el de una de las dos siembras, localizado igual. Devuelve cuántas asignaciones ha confirmado esta
    /// ejecución, para que la vía administrativa lo cuente como escritura. Si una fila ya no está pendiente o se retiró,
    /// la selección de ese Tenant TEC se deshace por conflicto de concurrencia (también si otra ejecución la confirmó entre la
    /// selección y la escritura). El conflicto corta la llamada: los Tenants TEC ya procesados quedan confirmados, los
    /// siguientes no se tocan y su recuento solo queda en el registro, no en el valor devuelto. Relanzarla es idempotente.
    /// </summary>
    internal static async Task<int> ConfirmarAsignacionesSembradasAsync(
        CaeManagerDbContext dbContextBootstrap, ILogger logger, CancellationToken cancellationToken)
    {
        var existentes = await dbContextBootstrap.Tenants
            .Where(t => NombresTenantsTec.Contains(t.Nombre) || NombresTenantsTce.Contains(t.Nombre))
            .Select(t => new { t.Id, t.Nombre, t.DatosDemoCompletadosEnUtc })
            .ToListAsync(cancellationToken);

        var sinMarcador = existentes.Where(t => t.DatosDemoCompletadosEnUtc is null).Select(t => t.Nombre).ToList();
        if (sinMarcador.Count > 0)
            throw new InvalidOperationException(
                $"La confirmación de las asignaciones de la demostración Inbound no escribe en {string.Join(", ", sinMarcador)}: " +
                "ya existen sin el marcador de datos de demo, así que no son de la siembra.");

        var tenantsTec = existentes.Where(t => NombresTenantsTec.Contains(t.Nombre)).Select(t => t.Id).ToList();
        var tenantsTce = existentes.Where(t => NombresTenantsTce.Contains(t.Nombre)).Select(t => t.Id).ToList();
        var hoy = DiaDeNegocio.Hoy().ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);

        var confirmadas = 0;
        foreach (var tenantId in tenantsTec)
        {
            using (AmbitoTenantExplicito.Establecer(tenantId))
            {
                var pendientes = dbContextBootstrap.AsignacionesTrabajadorContratoAcceso
                    .Where(a => a.Estado == EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar
                                && a.RetiradaEnUtc == null && a.AsignadaEnUtc < hoy
                                && tenantsTce.Contains(a.TenantTceId));
                var candidatas = await pendientes
                    .Select(a => new { a.Id, a.AsignadaEnUtc })
                    .ToListAsync(cancellationToken);
                var sembradas = candidatas.Where(a => a.AsignadaEnUtc.TimeOfDay == TimeSpan.Zero).Select(a => a.Id).ToList();
                if (sembradas.Count == 0)
                    continue;

                // Todas se seleccionaron pendientes y sin retirar. Repetir ambas condiciones en el UPDATE protege cada
                // fila. ExecuteUpdateAsync no avisa si faltó alguna, así que se comprueba antes de confirmar el lote.
                confirmadas += await dbContextBootstrap.Database.CreateExecutionStrategy().ExecuteAsync(async ct =>
                {
                    await using var transaccion = await dbContextBootstrap.Database.BeginTransactionAsync(ct);
                    var actualizadas = await pendientes
                        .Where(a => sembradas.Contains(a.Id))
                        .ExecuteUpdateAsync(s => s
                            .SetProperty(a => a.Estado, EstadoAsignacionTrabajadorContrato.Confirmada)
                            .SetProperty(a => a.DecididaEnUtc, a => (DateTime?)a.AsignadaEnUtc), ct);
                    if (actualizadas != sembradas.Count)
                    {
                        logger.LogWarning(
                            "Conflicto al confirmar las asignaciones sembradas de un Tenant TEC de la demostración Inbound: se deshace su lote; ya quedaron confirmadas {Confirmadas} de Tenants TEC anteriores.",
                            confirmadas);
                        var conflicto = ConcurrenciaOptimista.Conflicto("la asignación");
                        throw new DbUpdateConcurrencyException($"{conflicto.Codigo}: {conflicto.Mensaje}");
                    }

                    await transaccion.CommitAsync(ct);
                    return actualizadas;
                }, cancellationToken);
            }
        }

        if (confirmadas > 0)
            logger.LogInformation("Confirmadas {Confirmadas} asignaciones sembradas de la demostración Inbound.", confirmadas);

        return confirmadas;
    }
}
