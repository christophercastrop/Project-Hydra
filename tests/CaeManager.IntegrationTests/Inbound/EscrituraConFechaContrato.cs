using CaeManager.Application.Common;
using CaeManager.Application.DependencyInjection;
using CaeManager.Domain.Common;
using CaeManager.Infrastructure.Persistence;
using MediatR;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.IntegrationTests.Inbound;

internal static class EscrituraConFechaContrato
{
    // Ejecuta el registro específico del comando dentro de la restauración del circuito, igual que en AddApplication.
    public static async Task<Result> EjecutarAsync<TComando>(
        CaeManagerDbContext contexto, TComando comando, IRequestHandler<TComando, Result> handler)
        where TComando : ICommand
    {
        await using var proveedor = new ServiceCollection().AddApplication()
            .AddSingleton<IUnitOfWork>(contexto).BuildServiceProvider();
        var traduccion = proveedor.GetRequiredService<IPipelineBehavior<TComando, Result>>();
        var restauracion = new RestauracionCambiosDeComandoBehavior<TComando, Result>(proveedor);
        return await restauracion.Handle(comando,
            ct => traduccion.Handle(comando, token => handler.Handle(comando, token), ct), CancellationToken.None);
    }
}
