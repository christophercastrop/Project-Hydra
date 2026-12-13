namespace CaeManager.Domain.Auditoria;

/// <summary>
/// Una entidad que, en el guardado que la modifica, pide que su fila de auditoría
/// lleve una acción propia (p. ej. <see cref="RegistroAuditoria.AccionRestaurado"/>)
/// en lugar del genérico «Modificado». La fila sigue escribiéndola el
/// interceptor, en la misma transacción que el cambio y con el mismo Actor real,
/// Usuario simulado y vía de acceso: lo único que cambia es el nombre de la acción.
///
/// <para>
/// Cada marca es transitoria y de un solo uso. El interceptor consume todas en orden y escribe una fila por acción
/// con los datos del mismo guardado. Una modificación posterior sin marca vuelve a ser «Modificado».
/// Las marcas no renombran un alta. Para eso está
/// <see cref="IAccionAuditoriaAlta"/>.
/// </para>
/// </summary>
public interface IAccionAuditoriaPropia
{
    /// <summary>Devuelve y borra la primera acción pendiente. Devuelve <c>null</c> cuando ya no queda ninguna.</summary>
    string? ConsumirAccionAuditoria();
}
