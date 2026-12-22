using MediatR;

namespace CaeManager.Web.Features.Centros.Components;

/// <summary>
/// Punto de extensión de Centro 360 (ADR-013, mecanismo 10): el módulo que sabe lo hablado sobre un Centro aporta la
/// consulta y el componente. El componente recibe el parámetro <c>Datos</c>. <see cref="Cargar"/> devuelve <c>null</c> si
/// quien consulta no tiene esa lectura, y entonces no hay pestaña.
/// </summary>
public sealed record PestanaConversacionesDeCentro(Type Componente, Func<IMediator, Guid, CancellationToken, Task<object?>> Cargar);
