using CaeManager.Application.Asignaciones;
using CaeManager.Domain.Proyectos;

namespace CaeManager.Application.Proyectos;

/// <summary>Implementación en Outbound del puerto <see cref="IBajaDeTecnicosDeTrabajador"/> del Núcleo.</summary>
public class BajaDeTecnicosDeTrabajador(IProyectoTecnicoRepository tecnicos) : IBajaDeTecnicosDeTrabajador
{
    public async Task DarDeBajaAsync(Guid trabajadorId, DateOnly fecha, CancellationToken cancellationToken = default)
    {
        foreach (var tecnico in await tecnicos.ObtenerSinBajaCumplidaDeTrabajadorAsync(trabajadorId, fecha, cancellationToken))
            tecnico.DarDeBajaPorEliminacion(fecha);
    }
}
