using CaeManager.Infrastructure.FileStorage;
using CaeManager.Infrastructure.Inbound.FileStorage;
using CaeManager.Infrastructure.Outbound.FileStorage;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.IntegrationTests;

internal static class ReferenciasDePurga
{
    internal static IServiceProvider Servicios { get; } = new ServiceCollection()
        .AddSingleton(new ModulosConReferenciasArchivo([ReferenciasArchivoOutbound.NombreDelModulo, ReferenciasArchivoInbound.NombreDelModulo]))
        .AddSingleton<IContribucionReferenciasArchivo, ReferenciasArchivoOutbound>()
        .AddSingleton<IContribucionReferenciasArchivo, ReferenciasArchivoInbound>()
        .BuildServiceProvider();
}
