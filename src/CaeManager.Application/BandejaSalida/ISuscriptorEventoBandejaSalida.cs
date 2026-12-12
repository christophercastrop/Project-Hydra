namespace CaeManager.Application.BandejaSalida;

/// <summary>
/// Una reacción a los hechos de la bandeja de salida (plan Inbound § 3.1, «Reacciones»). El despachador la llama dentro de
/// una transacción propia por (evento, suscriptor), en el ámbito del Tenant propietario del evento, con un scope de DI nuevo:
/// lo que el suscriptor escriba con sus repositorios de ese scope se guarda en el mismo <c>SaveChanges</c> que la marca de
/// procesado, y se confirma o se deshace con ella.
///
/// <para>
/// <b>Reglas del suscriptor.</b>
/// <list type="bullet">
/// <item><see cref="Nombre"/> es estable: es la clave de su marca de procesado. Cambiarlo hace que reprocese todo.</item>
/// <item>No guarda ni abre transacciones: el despachador lo hace por él. Un <c>SaveChanges</c> propio rompería la
/// atomicidad entre el efecto y la marca.</item>
/// <item>La entrega es al menos una vez: si su efecto sale del proceso (un correo, una llamada externa), tiene que ser
/// idempotente por sí mismo, porque la marca solo protege lo que se escribe en la base en esa transacción.</item>
/// <item>Si lanza, el evento entero cuenta un fallo y se reintenta con espera; los suscriptores que ya marcaron no se
/// repiten.</item>
/// </list>
/// </para>
/// </summary>
public interface ISuscriptorEventoBandejaSalida
{
    /// <summary>Nombre estable del suscriptor (como mucho 120 caracteres), con su módulo.</summary>
    string Nombre { get; }

    /// <summary>Si atiende los eventos de este <paramref name="tipo"/>.</summary>
    bool Atiende(string tipo);

    /// <summary>Devuelve el instante UTC usado para el efecto. El despachador lo guarda como marca del mismo intento.</summary>
    Task<DateTime> ProcesarAsync(EventoBandejaSalidaLeido evento, CancellationToken cancellationToken);
}

/// <summary>
/// Lo que el suscriptor recibe de un evento: el hecho registrado, sin las columnas del despacho. No hay garantía de orden
/// entre eventos (ni de confirmación ni de despacho): una reacción no puede depender de recibirlos en el orden en que
/// ocurrieron; si lo necesita, compara <see cref="OcurridoEnUtc"/> con el estado que ya aplicó.
/// </summary>
public sealed record EventoBandejaSalidaLeido(
    Guid Id,
    string Tipo,
    short VersionEsquema,
    Guid AgregadoId,
    string Payload,
    DateTime OcurridoEnUtc);
