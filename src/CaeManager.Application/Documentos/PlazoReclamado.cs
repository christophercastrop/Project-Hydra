namespace CaeManager.Application.Documentos;

/// <summary>
/// El vencimiento de un Documento tal como se le enseñó a quien confirma: su fecha efectiva y, si no es la propia, el Centro de
/// Trabajo que la adelanta. El envío lo compara con el que calcula él mismo y no sale si algo cambió entre la revisión y el envío.
/// </summary>
/// <param name="CentroId"><c>null</c> si la fecha es la propia del Documento.</param>
public sealed record PlazoReclamado(Guid DocumentoId, DateOnly Fecha, Guid? CentroId);
