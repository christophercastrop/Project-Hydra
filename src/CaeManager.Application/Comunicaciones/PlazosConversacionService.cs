using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using Microsoft.Extensions.Options;

namespace CaeManager.Application.Comunicaciones;

public record OperacionDeConversacion(Guid OperadorCaeTenantId, Guid AsignacionOperacionId);

/// <summary>
/// Lo que <see cref="IContextoOperativoConversacionService.ResolverAsync"/> recibe de un hilo, como clave de la resolución
/// agrupada. Es un valor, nunca nulo, aunque el hilo no tenga Cliente empresarial ni Empresa: un <c>Guid?</c> nulo no
/// puede ser clave de diccionario.
/// </summary>
public readonly record struct CoordenadasConversacion(Guid? ClienteEmpresarialId, Guid? EmpresaId);

public interface IContextoOperativoConversacionService
{
    Task<OperacionDeConversacion?> ResolverAsync(Guid propietarioTenantId, Guid? clienteEmpresarialId, Guid? empresaId,
        CancellationToken cancellationToken);

    /// <summary>
    /// Avisa al Operador CAE de <paramref name="operacion"/> del evento pendiente de una conversación Crítica y lo confirma en
    /// ella (<see cref="Conversacion.ConfirmarAvisoCritica"/>), las dos cosas o ninguna. Si la conversación cambió desde que se
    /// cargó, si ese Operador CAE ya no la lleva o no tiene destinatarios, o si quien llama ya tiene una transacción abierta,
    /// lanza sin guardar ningún aviso y el evento sigue pendiente. Si el evento ya no está pendiente, no guarda nada, aunque
    /// también lanza si la Asignación de Operación dejó de estar vigente.
    /// </summary>
    Task AvisarCriticaAsync(OperacionDeConversacion operacion, Guid eventoId, CancellationToken cancellationToken);

    /// <summary>
    /// Resuelve varios hilos del mismo Tenant propietario, con el mismo resultado que <see cref="ResolverAsync"/> para
    /// cada uno. Por defecto, una resolución por coordenadas distintas; la implementación de Infrastructure la responde
    /// con una sola lectura.
    /// </summary>
    async Task<IReadOnlyDictionary<CoordenadasConversacion, OperacionDeConversacion?>> ResolverVariasAsync(
        Guid propietarioTenantId, IReadOnlyCollection<CoordenadasConversacion> coordenadas, CancellationToken cancellationToken)
    {
        var resultado = new Dictionary<CoordenadasConversacion, OperacionDeConversacion?>();
        foreach (var hilo in coordenadas.Distinct())
            resultado[hilo] = await ResolverAsync(propietarioTenantId, hilo.ClienteEmpresarialId, hilo.EmpresaId, cancellationToken);
        return resultado;
    }
}

/// <summary>Fechas de Madrid configurables por Operador CAE mediante configuración de despliegue.</summary>
public class CalendariosOperadorCaeOptions
{
    public const string Seccion = "CalendariosOperadorCae";
    public Dictionary<Guid, DateOnly[]> Festivos { get; set; } = [];
}

public class PlazosConversacionService(IContextoOperativoConversacionService contexto, IOptions<CalendariosOperadorCaeOptions> opciones)
{
    public async Task<CalendarioLaboralOperadorCae?> ObtenerCalendarioAsync(Conversacion conversacion, CancellationToken cancellationToken)
    {
        var hilo = Coordenadas(conversacion);
        var operacion = await contexto.ResolverAsync(conversacion.TenantId, hilo.ClienteEmpresarialId, hilo.EmpresaId, cancellationToken);
        return Calendario(operacion);
    }

    /// <summary>
    /// Calendario de cada conversación con el mismo criterio que <see cref="ObtenerCalendarioAsync"/>, agrupando la resolución
    /// por Tenant propietario: un número fijo de lecturas por página, no una por conversación.
    /// </summary>
    public async Task<Dictionary<Guid, CalendarioLaboralOperadorCae?>> ObtenerCalendariosAsync(
        IReadOnlyCollection<Conversacion> conversaciones, CancellationToken cancellationToken)
    {
        var resultado = new Dictionary<Guid, CalendarioLaboralOperadorCae?>();
        foreach (var porTenant in conversaciones.GroupBy(c => c.TenantId))
        {
            var operaciones = await contexto.ResolverVariasAsync(
                porTenant.Key, porTenant.Select(Coordenadas).Distinct().ToList(), cancellationToken);
            foreach (var conversacion in porTenant)
                resultado[conversacion.Id] = Calendario(operaciones.GetValueOrDefault(Coordenadas(conversacion)));
        }
        return resultado;
    }

    private static CoordenadasConversacion Coordenadas(Conversacion conversacion) =>
        new(conversacion.ClienteId, conversacion.EmpresaId);

    private CalendarioLaboralOperadorCae? Calendario(OperacionDeConversacion? operacion) =>
        operacion is null ? null : new CalendarioLaboralOperadorCae(opciones.Value.Festivos.GetValueOrDefault(operacion.OperadorCaeTenantId, []));

    public static DateTimeOffset Vencimiento(PrioridadConversacion prioridad, DateTimeOffset primerEntrante,
        CalendarioLaboralOperadorCae calendario) => prioridad switch
        {
            PrioridadConversacion.Critica => calendario.SumarTiempoLaborable(primerEntrante, TimeSpan.FromHours(1)),
            PrioridadConversacion.Urgente => calendario.SumarTiempoLaborable(primerEntrante, TimeSpan.FromHours(4)),
            PrioridadConversacion.Normal => calendario.SumarDiasLaborables(primerEntrante, 1),
            _ => throw new ArgumentOutOfRangeException(nameof(prioridad))
        };

    public static DateTime? PrimerEntranteSinRespuesta(IEnumerable<Mensaje> mensajes)
    {
        // Un acuse automático no es una respuesta: el plazo sigue corriendo.
        var ultimoSaliente = mensajes.Where(m => m.Direccion == DireccionMensaje.Saliente && !m.EsAutomatico)
            .Select(m => (DateTime?)m.FechaUtc).Max();
        return mensajes.Where(m => m.Direccion == DireccionMensaje.Entrante && !m.EsAutomatico
                                   && (ultimoSaliente is null || m.FechaUtc > ultimoSaliente))
            .Select(m => (DateTime?)m.FechaUtc).Min();
    }
}
