namespace CaeManager.Web.Components.Workspace;

/// <summary>
/// Punto de extensión del Context Workspace (ADR-013, como <see cref="CaeManager.Web.Components.Inicio.ComponenteDeInicio"/>): un módulo
/// registra por DI el panel de su entidad y el Núcleo lo pinta sin conocer ningún tipo del módulo.
/// </summary>
/// <param name="Componente">Panel con los parámetros EntidadId, PestanaActiva y PestanaActivaChanged. Decide con su propia Query qué enseña y a quién.</param>
/// <param name="Rotulo">Nombre genérico de la entidad en el idioma activo: lo que dice el marco al restaurar el panel desde la URL.</param>
public sealed record PanelDeWorkspace(EntidadWorkspace Tipo, Type Componente, Func<string> Rotulo);
