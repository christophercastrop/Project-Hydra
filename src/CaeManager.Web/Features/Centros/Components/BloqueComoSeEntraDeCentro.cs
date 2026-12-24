namespace CaeManager.Web.Features.Centros.Components;

/// <summary>
/// Punto de extensión de Centro 360 (ADR-013, mecanismo 10): el módulo que sabe cómo se ha entrado en un Centro aporta el
/// componente del bloque lateral. Recibe los parámetros <c>CentroId</c> y <c>SinGestionCae</c> y hace su propia lectura, así
/// que no retrasa el resto de la página. Sin registro, no hay bloque.
/// </summary>
public sealed record BloqueComoSeEntraDeCentro(Type Componente);
