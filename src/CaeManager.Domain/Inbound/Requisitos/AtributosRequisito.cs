using CaeManager.Domain.Documentos;
using CaeManager.Domain.Trabajadores;

namespace CaeManager.Domain.Inbound.Requisitos;

/// <summary>
/// Los atributos que el Gestor CAE del Tenant TCE fija en un requisito de su plantilla (tarjeta 9; plan backend Inbound
/// § 2.3, <c>RequisitoPlantilla</c>). Es un valor: <see cref="RequisitoPlantilla"/> lo valida contra su tipo de documento y
/// su plantilla al añadirse o editarse, y lo guarda en columnas propias.
/// </summary>
public sealed record AtributosRequisito(
    OrigenRequisito Origen,
    ModoVigenciaRequisito ModoVigencia,
    int? VigenciaMeses,
    int? ToleranciaDias,
    bool BloqueaAcceso,
    string? Criterio,
    // shortcut: SePideA queda sin leerse en el Trabajador; en la Empresa contratista sigue vigente (decisión 2026-11-17)
    DestinatarioRequisito SePideA,
    TiposContratacion TiposContratacion,
    IReadOnlyList<string> Equivalencias,
    AmbitoDocumentoRequisito AmbitoDocumento)
{
    /// <summary>Criterio de validación que lee el Gestor CAE y la IA, como en la tarjeta 9.</summary>
    public const int LongitudMaximaCriterio = 600;

    public const int VigenciaMaximaMeses = 120;

    public const int MaximoEquivalencias = 10;

    public const int LongitudMaximaEquivalencia = 200;

    public const int ToleranciaMaximaDias = TipoDocumentoCentro.ToleranciaMaximaDias;

    public const int LongitudMaximaBaseNormativa = 300;

    public const int LongitudMaximaReferenciaNormativa = 500;

    /// <summary>Si el requisito no acreditado bloquea también el pago (IN-06). Por defecto no.</summary>
    public bool BloqueaPago { get; init; }

    /// <summary>
    /// Base normativa citada (IN-05): texto libre corto, por ejemplo «RD 171/2004, art. 4». Opcional mientras los Commands no
    /// la reciban; el nivel de origen no depende de ella.
    /// </summary>
    public string? BaseNormativa { get; init; }

    /// <summary>Referencia opcional de la base normativa (un enlace o un identificador oficial); exige la cita.</summary>
    public string? ReferenciaNormativa { get; init; }
}
