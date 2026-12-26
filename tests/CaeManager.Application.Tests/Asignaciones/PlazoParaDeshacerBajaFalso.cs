using CaeManager.Application.Asignaciones;
using CaeManager.Domain.Asignaciones;

namespace CaeManager.Application.Tests.Asignaciones;

/// <summary>El plazo ya decidido, para las pruebas de reapertura que no van de él.</summary>
public class PlazoParaDeshacerBajaFalso(bool abierto = true) : IPlazoParaDeshacerBajaService
{
    public DateTime? PedidoUtc { get; private set; }

    public Task<bool> EstaAbiertoAsync(Asignacion asignacion, DateTime pedidoUtc, CancellationToken cancellationToken = default)
    {
        PedidoUtc = pedidoUtc;
        return Task.FromResult(abierto);
    }
}
