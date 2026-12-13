namespace CaeManager.Domain.Inbound.EvidenciasInbound;

/// <summary>
/// Un elemento propuesto para una validación en lote: el Documento original presentado en un contrato de acceso, con el Tenant
/// TCE en el que vive ese contrato y el Centro al que da acceso.
/// </summary>
/// <param name="TenantTceId">El Tenant TCE del contrato de acceso (su TenantId, el Tenant propietario): un lote nunca cruza Tenants TCE.</param>
/// <param name="CentroId">El Centro del contrato de acceso: el lote compara Centros, no contratos (Q1 y Q15).</param>
/// <param name="TrabajadorId">Null en un Documento de la Empresa contratista: nunca entra en un lote.</param>
/// <param name="TipoDocumentoId">El requisito que acredita; null si el catálogo no tiene tipo: sin requisito no hay lote.</param>
public readonly record struct ElementoLoteValidacionInbound(
    Guid TenantTceId,
    Guid CentroId,
    Guid ContratoAccesoId,
    Guid DocumentoOrigenId,
    Guid? TrabajadorId,
    Guid? TipoDocumentoId);

/// <summary>Por qué un lote de validación no se admite (Q15 y Q16).</summary>
public enum MotivoRechazoLoteValidacionInbound
{
    LoteVacio = 0,
    ElementoSinTrabajador = 1,
    ElementoSinRequisito = 2,
    TrabajadoresDistintos = 3,
    RequisitosDistintos = 4,
    DocumentosDistintos = 5,
    CentroRepetido = 6,
    TenantsTceDistintos = 7,
    ElementoConIdentificadorVacio = 8
}

/// <summary>
/// Regla del lote de validación Inbound (decisión de Chris Q15, 2026-11-25): un lote solo vale para el mismo requisito del
/// mismo Trabajador en varios Centros, es decir, el mismo Documento original presentado en contratos de acceso de Centros
/// distintos. Documentos distintos, requisitos distintos o Trabajadores distintos nunca van juntos, por mucho que cada uno salga
/// «Todo correcto».
/// <para>
/// Se compara por Centro y no por contrato de acceso: un Centro puede tener a la vez varios contratos de acceso (Q1), y dos
/// contratos del mismo Centro no son «varios Centros». El lote tampoco cruza Tenants TCE: cada Tenant TCE, como Tenant
/// propietario de sus contratos de acceso, valida lo suyo, aunque el mismo Operador CAE opere varios Tenants TCE. Q16 lo
/// refuerza: nada se da por bueno porque lo haya validado otro Operador CAE. Es la primera guarda tras el lote vacío, para que
/// el motivo devuelto nunca oculte un cruce entre Tenants TCE.
/// </para>
/// <para>
/// Un lote de un solo elemento se admite: equivale a validar ese Documento en su único contrato de acceso, y la regla no exige
/// un mínimo de dos. Quien construya la pantalla decide si lo ofrece como lote o como validación suelta.
/// </para>
/// Esta regla solo comprueba la composición del lote. B-27 exige además la lectura con IA, el límite de 25 Centros
/// y la revisión del original completo (decisión del 2026-12-13).
/// </summary>
public static class ReglaLoteValidacionInbound
{
    /// <summary>Null si el lote se admite; si no, el primer motivo por el que no.</summary>
    public static MotivoRechazoLoteValidacionInbound? MotivoDeRechazo(IReadOnlyCollection<ElementoLoteValidacionInbound> elementos)
    {
        ArgumentNullException.ThrowIfNull(elementos);
        if (elementos.Count == 0)
            return MotivoRechazoLoteValidacionInbound.LoteVacio;

        if (elementos.Select(e => e.TenantTceId).Distinct().Count() > 1)
            return MotivoRechazoLoteValidacionInbound.TenantsTceDistintos;

        if (elementos.Any(e => e.TrabajadorId.GetValueOrDefault() == Guid.Empty))
            return MotivoRechazoLoteValidacionInbound.ElementoSinTrabajador;
        if (elementos.Any(e => e.TipoDocumentoId.GetValueOrDefault() == Guid.Empty))
            return MotivoRechazoLoteValidacionInbound.ElementoSinRequisito;
        if (elementos.Any(e => e.TenantTceId == Guid.Empty || e.CentroId == Guid.Empty
            || e.ContratoAccesoId == Guid.Empty || e.DocumentoOrigenId == Guid.Empty))
            return MotivoRechazoLoteValidacionInbound.ElementoConIdentificadorVacio;

        if (elementos.Select(e => e.TrabajadorId).Distinct().Count() > 1)
            return MotivoRechazoLoteValidacionInbound.TrabajadoresDistintos;
        if (elementos.Select(e => e.TipoDocumentoId).Distinct().Count() > 1)
            return MotivoRechazoLoteValidacionInbound.RequisitosDistintos;
        if (elementos.Select(e => e.DocumentoOrigenId).Distinct().Count() > 1)
            return MotivoRechazoLoteValidacionInbound.DocumentosDistintos;

        // Varios Centros: cada elemento es un Centro distinto. El mismo contrato de acceso dos veces es también el mismo Centro
        // (un contrato da acceso a un solo Centro), aunque quien llama pasara Centros distintos por error.
        if (elementos.Select(e => e.CentroId).Distinct().Count() != elementos.Count
            || elementos.Select(e => e.ContratoAccesoId).Distinct().Count() != elementos.Count)
            return MotivoRechazoLoteValidacionInbound.CentroRepetido;

        return null;
    }

    public static bool EsLoteValido(IReadOnlyCollection<ElementoLoteValidacionInbound> elementos) =>
        MotivoDeRechazo(elementos) is null;
}
