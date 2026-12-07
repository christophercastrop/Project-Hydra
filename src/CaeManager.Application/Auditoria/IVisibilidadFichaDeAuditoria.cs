namespace CaeManager.Application.Auditoria;

/// <summary>
/// Comprueba por Id la lectura de la ficha en el ámbito efectivo del usuario y del Tenant propietario actual.
/// Cada módulo registra la comprobación de sus propios tipos de ficha, incluida su existencia.
/// Para Visita, se aplica la consulta de detalle con los filtros de borrado lógico de sus vínculos.
/// </summary>
public interface IVisibilidadFichaDeAuditoria
{
    /// <summary>El discriminador exacto que utiliza el registro de auditoría para la ficha.</summary>
    string EntidadTipo { get; }
    Task<bool> EsVisibleAsync(Guid entidadId, CancellationToken cancellationToken);
}
