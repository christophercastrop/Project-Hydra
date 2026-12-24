using CaeManager.Domain.Common;

namespace CaeManager.Application.Trabajadores;

/// <summary>
/// Puerto de contribución del Núcleo (ADR-013, mecanismo 10): un módulo en el que el Trabajador vuelve a contar al
/// restaurarlo puede impedirlo. Se pregunta con el Trabajador ya restaurado y dentro de la transacción del comando: si
/// alguna regla falla, se deshace todo.
/// </summary>
public interface IReglaAlRestaurarTrabajador
{
    Task<Result> ComprobarAsync(Guid trabajadorId, CancellationToken cancellationToken);
}
