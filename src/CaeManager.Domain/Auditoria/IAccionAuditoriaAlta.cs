namespace CaeManager.Domain.Auditoria;

/// <summary>
/// Una entidad cuya alta es un acto de negocio con nombre propio (p. ej. <see cref="RegistroAuditoria.AccionCredencialEmitida"/>)
/// y pide que su fila de auditoría lleve esa acción en lugar del genérico «Creado». La fila sigue escribiéndola el
/// interceptor, en la misma transacción que el alta, con la fila entera (enmascarada como cualquier alta) y con el mismo
/// Actor real, Usuario simulado y vía de acceso: lo único que cambia es el nombre de la acción.
///
/// <para>
/// Si la entidad también implementa <see cref="IAccionAuditoriaPropia"/>, las acciones encadenadas antes del primer
/// guardado se registran después del alta. Sin esta interfaz el alta sigue siendo solo «Creado» (p. ej. un contrato
/// al que se le fijan las condiciones al crearlo). La acción de alta sale del estado de la entidad.
/// </para>
/// </summary>
public interface IAccionAuditoriaAlta
{
    /// <summary>La acción de la fila de auditoría del alta; <c>null</c> para el genérico «Creado».</summary>
    string? AccionAuditoriaAlta { get; }
}
