using CaeManager.Domain.Integraciones;

namespace CaeManager.Application.Tests.Integraciones;

public sealed class EventoWebhookRepositorioFalso : IEventoWebhookRepository
{
    public List<EventoWebhook> Eventos { get; } = [];

    public Task<EventoWebhook?> ReclamarSiguientePendienteAsync(ProveedorIntegracion proveedor, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<EventoWebhook?> RenovarReclamoAsync(Guid id, int intentosAlReclamar, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<IReadOnlyList<Guid>> ObtenerIdsEstancadosAsync(
        ProveedorIntegracion proveedor, TimeSpan umbral, int maximo, IReadOnlyCollection<Guid> excluidos,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<IReadOnlyCollection<Guid>> FiltrarEstancadosAsync(
        ProveedorIntegracion proveedor, TimeSpan umbral, IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<EventoWebhook?> RecuperarEstancadoAsync(
        Guid id, TimeSpan umbral, Func<EventoWebhook, Task>? antesDeGuardar = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task AplazarRecuperacionAsync(Guid id, TimeSpan umbral, DateTime ahoraUtc, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<EventoWebhook?> DevolverAPendienteAsync(Guid id, int intentosAlReclamar, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<IReadOnlyList<EventoWebhook>> ObtenerParaRedactarAsync(
        DateTime limiteUtc, int maximo, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<IReadOnlyList<EventoWebhook>> ObtenerRetenidosAsync(Guid conexionId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<EventoWebhook>>(
            Eventos.Where(e => e.ConexionIntegracionId == conexionId && e.Estado == EstadoEventoWebhook.Retenido).ToList());

    public Task<bool> ExistenRecuperacionesSinIngerirAsync(Guid conexionId, CancellationToken cancellationToken = default) =>
        Task.FromResult(Eventos.Any(e => e.ConexionIntegracionId == conexionId && e.EsRecuperacionHueco
            && e.Estado is EstadoEventoWebhook.Pendiente or EstadoEventoWebhook.Procesando or EstadoEventoWebhook.Retenido));

    public Task<IReadOnlyList<string>> ObtenerPayloadsDeRecuperacionesEnCursoAsync(Guid conexionId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<string>>(Eventos
            .Where(e => e.ConexionIntegracionId == conexionId && e.EsRecuperacionHueco
                && e.Estado is EstadoEventoWebhook.Pendiente or EstadoEventoWebhook.Procesando)
            .Select(e => e.PayloadCrudo)
            .ToList());

    public void Agregar(EventoWebhook evento) => Eventos.Add(evento);

    /// <summary>Los intentos que tenía el evento cada vez que se volvió a seguir: lo cambiado antes de volver no se guarda.</summary>
    public List<int> IntentosAlVolverASeguir { get; } = [];

    public void VolverASeguir(EventoWebhook evento) => IntentosAlVolverASeguir.Add(evento.Intentos);
}
