namespace CaeManager.Web.Components.Workspace;

/// <summary>
/// Entidades de primer nivel que el Context Workspace sabe mostrar. El
/// nombre de cada valor coincide a propósito con el nombre simple de la
/// clase de Domain correspondiente (Cliente, Empresa, Subcontrata, Centro,
/// Trabajador, Vehiculo, Documento, ContratoAcceso) — es el mismo texto que
/// AuditoriaInterceptor guarda en RegistroAuditoria.EntidadTipo, así que
/// <see cref="EntidadWorkspace"/> se puede usar directamente para filtrar
/// la pestaña "Historial"/"Actividad" sin una tabla de mapeo aparte.
/// Excepciones: <see cref="DocumentoPorValidar"/> no es una clase de Domain
/// sino una fila de la cola de validación; su panel no tiene Historial.
/// <see cref="ContratoAccesoRecibido"/> no es otra clase de Domain, sino el
/// mismo contrato de acceso visto por la Empresa contratista, con su propio
/// panel porque lo lee por otro camino. No filtra auditoría.
/// </summary>
public enum EntidadWorkspace
{
    Cliente,
    Empresa,
    Subcontrata,
    Centro,
    Trabajador,
    Vehiculo,
    Documento,
    DocumentoPorValidar,
    ContratoAcceso,
    ContratoAccesoRecibido
}
