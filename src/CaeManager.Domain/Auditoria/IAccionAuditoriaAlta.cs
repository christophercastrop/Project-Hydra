namespace CaeManager.Domain.Auditoria;

/// <summary>
/// Una entidad cuya alta es un acto de negocio con nombre propio (p. ej. <see cref="RegistroAuditoria.AccionCredencialEmitida"/>)
/// y pide que su fila de auditoría lleve esa acción en lugar del genérico «Creado». La fila sigue escribiéndola el
/// interceptor, en la misma transacción que el alta, con la fila entera (enmascarada como cualquier alta) y con el mismo
/// Actor real, Usuario simulado y vía de acceso: lo único que cambia es el nombre de la acción.
///
/// <para>
/// Es una interfaz aparte de <see cref="IAccionAuditoriaPropia"/> a propósito. Aquella es una marca transitoria que solo
/// renombra un «Modificado», y una entidad que la ponga antes de su primer guardado (p. ej. un contrato al que se le
/// fijan las condiciones en el mismo alta) sigue quedando como «Creado». Esta no es una marca: la acción sale del estado
/// de la entidad, el interceptor solo la lee con la entidad en alta y <c>null</c> deja el «Creado».
/// </para>
/// </summary>
public interface IAccionAuditoriaAlta
{
    /// <summary>La acción de la fila de auditoría del alta; <c>null</c> para el genérico «Creado».</summary>
    string? AccionAuditoriaAlta { get; }
}
