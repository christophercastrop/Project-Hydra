namespace CaeManager.Web.Components.Workspace;

/// <summary>
/// Entidades de primer nivel que el Context Workspace sabe mostrar. El
/// nombre de cada valor coincide a propósito con el nombre simple de la
/// clase de Domain correspondiente (Cliente, Empresa, Subcontrata, Centro,
/// Trabajador, Vehiculo, Documento, ContratoAcceso) — es el mismo texto que
/// AuditoriaInterceptor guarda en RegistroAuditoria.EntidadTipo, así que
/// <see cref="EntidadWorkspace"/> se puede usar directamente para filtrar
/// la pestaña "Historial"/"Actividad" sin una tabla de mapeo aparte.
<<<<<<< HEAD
/// Excepción: <see cref="DocumentoPorValidar"/> no es una clase de Domain
/// sino una fila de la cola de validación; su panel no tiene Historial.
=======
/// La excepción es <see cref="ContratoAccesoRecibido"/>: no es otra clase de
/// Domain, sino el mismo contrato de acceso visto por la Empresa contratista,
/// con su propio panel porque lo lee por otro camino. No filtra auditoría.
>>>>>>> 83df41c547ba97d7cf76c42911a33da4bc7b1a44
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
<<<<<<< HEAD
    DocumentoPorValidar,
    ContratoAcceso
=======
    ContratoAcceso,
    ContratoAccesoRecibido
>>>>>>> 83df41c547ba97d7cf76c42911a33da4bc7b1a44
}
