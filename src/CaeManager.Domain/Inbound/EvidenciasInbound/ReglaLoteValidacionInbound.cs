namespace CaeManager.Domain.Inbound.EvidenciasInbound;

/// <summary>Un elemento propuesto para una validación en lote: el Documento original de un contrato de acceso (un Centro).</summary>
/// <param name="TrabajadorId">Null en un Documento de la Empresa contratista: nunca entra en un lote.</param>
/// <param name="TipoDocumentoId">El requisito que acredita; null si el catálogo no tiene tipo: sin requisito no hay lote.</param>
public readonly record struct ElementoLoteValidacionInbound(
    Guid ContratoAccesoId,
    Guid DocumentoOrigenId,
    Guid? TrabajadorId,
    Guid? TipoDocumentoId);

/// <summary>Por qué un lote de validación no se admite (Q15).</summary>
public enum MotivoRechazoLoteValidacionInbound
{
    LoteVacio = 0,
    ElementoSinTrabajador = 1,
    ElementoSinRequisito = 2,
    TrabajadoresDistintos = 3,
    RequisitosDistintos = 4,
    DocumentosDistintos = 5,
    CentroRepetido = 6
}

/// <summary>
/// Regla del lote de validación Inbound (decisión de Chris Q15, 2026-11-25): un lote solo vale para el mismo requisito del
/// mismo Trabajador en varios Centros, es decir, el mismo Documento original presentado en varios contratos de acceso.
/// Documentos distintos, requisitos distintos o Trabajadores distintos nunca van juntos, por mucho que cada uno salga
/// «Todo correcto». Es una regla pura sobre lo que se propone: no mira la lectura con IA, el tope ni el muestreo (B-27),
/// que se suman a esta regla y no la sustituyen.
/// </summary>
public static class ReglaLoteValidacionInbound
{
    /// <summary>Null si el lote se admite; si no, el primer motivo por el que no.</summary>
    public static MotivoRechazoLoteValidacionInbound? MotivoDeRechazo(IReadOnlyCollection<ElementoLoteValidacionInbound> elementos)
    {
        ArgumentNullException.ThrowIfNull(elementos);
        if (elementos.Count == 0)
            return MotivoRechazoLoteValidacionInbound.LoteVacio;

        if (elementos.Any(e => e.TrabajadorId is null))
            return MotivoRechazoLoteValidacionInbound.ElementoSinTrabajador;
        if (elementos.Any(e => e.TipoDocumentoId is null))
            return MotivoRechazoLoteValidacionInbound.ElementoSinRequisito;

        if (elementos.Select(e => e.TrabajadorId).Distinct().Count() > 1)
            return MotivoRechazoLoteValidacionInbound.TrabajadoresDistintos;
        if (elementos.Select(e => e.TipoDocumentoId).Distinct().Count() > 1)
            return MotivoRechazoLoteValidacionInbound.RequisitosDistintos;
        if (elementos.Select(e => e.DocumentoOrigenId).Distinct().Count() > 1)
            return MotivoRechazoLoteValidacionInbound.DocumentosDistintos;

        // Varios Centros: cada elemento es un contrato de acceso distinto.
        // shortcut: el contrato de acceso sustituye al Centro porque hoy cada contrato tiene un solo Centro (DL 1437), si un contrato llega a abarcar varios Centros la clave debe pasar a ser el Centro.
        if (elementos.Select(e => e.ContratoAccesoId).Distinct().Count() != elementos.Count)
            return MotivoRechazoLoteValidacionInbound.CentroRepetido;

        return null;
    }

    public static bool EsLoteValido(IReadOnlyCollection<ElementoLoteValidacionInbound> elementos) =>
        MotivoDeRechazo(elementos) is null;
}
