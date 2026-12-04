using CaeManager.Application.BandejaSalida;

namespace CaeManager.Application.Tests.BandejaSalida;

/// <summary>Recoge los hechos registrados; si se le pasa la unidad de trabajo, anota cuántos guardados había al registrar.</summary>
public sealed class BandejaSalidaFalsa(Func<int>? guardadosHastaAhora = null) : IBandejaSalidaEventos
{
    public List<(IEventoDominio Evento, int GuardadosAlRegistrar)> Registrados { get; } = [];

    public void Registrar(IEventoDominio evento) => Registrados.Add((evento, guardadosHastaAhora?.Invoke() ?? -1));
}
