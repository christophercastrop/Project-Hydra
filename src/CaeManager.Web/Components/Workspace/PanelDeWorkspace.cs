namespace CaeManager.Web.Components.Workspace;

/// <summary>
/// Punto de extensión del Context Workspace (ADR-013, como <see cref="CaeManager.Web.Components.Inicio.ComponenteDeInicio"/>): un módulo
/// registra por DI el panel de su entidad y el Núcleo lo pinta sin conocer ningún tipo del módulo.
/// </summary>
/// <param name="Componente">
/// Panel con los parámetros EntidadId, PestanaActiva y PestanaActivaChanged. Qué enseña y a quién lo decide con su propia Query, o bien
/// pinta solo lo que publica su lista (<c>DocumentoPorValidarWorkspacePanel</c>), y entonces la autoridad es la de la lectura de la lista.
/// </param>
/// <param name="Rotulo">Nombre genérico de la entidad en el idioma activo: lo que dice el marco al restaurar el panel desde la URL.</param>
public sealed record PanelDeWorkspace(EntidadWorkspace Tipo, Type Componente, Func<string> Rotulo);
