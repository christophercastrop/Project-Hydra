namespace CaeManager.Application.Auditoria;

/// <summary>
/// Puerto de contribución del Núcleo (ADR-013, mecanismo 10): un módulo que registra accesos a sus propios archivos
/// sensibles, con un identificador que no es el de un Documento, aporta el nombre con el que se enseñan en la consulta de
/// accesos. El Núcleo no nombra las entidades del módulo. Cada contribución lee con los filtros normales (Tenant activo) y
/// devuelve solo los identificadores que reconoce: lo que nadie reconoce se enseña con su identificador.
/// </summary>
public interface IContribucionTitulosDocumentoSensible
{
    Task<IReadOnlyDictionary<Guid, string>> ObtenerTitulosAsync(
        IReadOnlyCollection<Guid> recursos, CancellationToken cancellationToken);
}
