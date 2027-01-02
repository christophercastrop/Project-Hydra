using CaeManager.Application.Documentos;
using CaeManager.Application.Documentos.Eventos;
using CaeManager.Domain.Documentos;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace CaeManager.Application.Tests.Documentos;

internal static class PublicacionRevisionIa
{
    internal static ServiceProvider Crear(IAcreditacionDocumentoPlataformaRepository acreditaciones)
    {
        var servicios = new ServiceCollection();
        servicios.AddMediatR(cfg => cfg.RegisterServicesFromAssemblyContaining<VigenciaCambiadaEnRevisionIa>());
        servicios.AddSingleton(acreditaciones);
        // Se prueba la suscripción real anterior al guardado. La reevaluación posterior de Visitas
        // queda fuera de estas pruebas unitarias, como con PublisherFalso.
        servicios.RemoveAll<INotificationHandler<DocumentacionCambiadaEvent>>();
        return servicios.BuildServiceProvider();
    }
}
