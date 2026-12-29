using MediatR;

namespace CaeManager.Application.Tests;

/// <summary><see cref="IPublisher"/> que recoge lo publicado sin despachar a ningún handler.</summary>
public class PublisherFalso : IPublisher
{
    public List<INotification> Publicados { get; } = [];

    /// <summary>Lo que se comprueba en el momento de publicar, por ejemplo que ya se guardó.</summary>
    public Action? AlPublicar { get; init; }

    public Task Publish(object notification, CancellationToken cancellationToken = default)
    {
        AlPublicar?.Invoke();
        if (notification is INotification tipada) Publicados.Add(tipada);
        return Task.CompletedTask;
    }

    public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
        where TNotification : INotification
    {
        AlPublicar?.Invoke();
        Publicados.Add(notification);
        return Task.CompletedTask;
    }
}
