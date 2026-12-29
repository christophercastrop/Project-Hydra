using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.EvidenciasInbound;

namespace CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;

public sealed record GrupoValidacionInboundDto(
    Guid TrabajadorId, Guid PlantillaId, Guid RequisitoId, IReadOnlyList<Guid> Contratos);

/// <summary>El contrato de apertura también figura en el grupo. La revisión se confirma expresamente.</summary>
public sealed record LoteValidacionInbound(GrupoValidacionInboundDto Grupo, string Apertura, bool OriginalRevisado);

/// <summary>
/// Debe acreditar el requisito efectivo, la lectura B-26 y las exclusiones para este par y el usuario actual.
/// En el alta se consulta de nuevo bajo el bloqueo del original, también para D-12. Sin proveedor en producción
/// hasta que existan estos datos. Ni el nombre del tipo ni una declaración de la pantalla los sustituyen.
/// </summary>
public interface IAcreditacionLoteInbound
{
    Task<AcreditacionLoteInbound?> ObtenerAsync(ElementoLoteValidacionInbound elemento, CancellationToken ct);
}

public sealed record AcreditacionLoteInbound(
    Guid PlantillaId, Guid RequisitoId, string HuellaOriginal, bool? Renovacion, bool? TodoCorrecto,
    bool? AptitudMedica, bool? RiesgoEspecial, bool? Maquinaria, bool? SubidoPorQuienValida)
{
    internal const int Maximo = 25;

    internal bool Admite(ElementoLoteValidacionInbound elemento) =>
        Renovacion == true && TodoCorrecto == true && AptitudMedica == false && RiesgoEspecial == false
        && Maquinaria == false && SubidoPorQuienValida == false && PlantillaId != Guid.Empty && RequisitoId != Guid.Empty
        && EvidenciaInbound.EsHuellaSha256(HuellaOriginal)
        && ReglaLoteValidacionInbound.EsLoteValido([elemento]);
}

public sealed record AperturaLoteInbound(Guid UsuarioId, Guid ContratoId, Guid DocumentoId, string Huella);
public sealed record ConjuntoVeredictosInbound(Guid UsuarioId, Guid TenantTceId, Guid[] Veredictos);

public interface IProteccionLoteInbound
{
    string Proteger(AperturaLoteInbound apertura);
    AperturaLoteInbound? LeerApertura(string comprobante);
    string Proteger(ConjuntoVeredictosInbound conjunto);
    ConjuntoVeredictosInbound? LeerConjunto(string comprobante);
}

/// <summary>Deshacer exige el identificador y el comprobante. El vencimiento común solo informa del plazo.</summary>
public sealed class ResultadoLoteInbound(Guid primerVeredictoId, string comprobante, DateTimeOffset efectivoDesdeUtc)
    : Result<Guid>(primerVeredictoId, true, Error.Ninguno)
{
    public string ComprobanteDeshacer { get; } = comprobante;
    public DateTimeOffset EfectivoDesdeUtc { get; } = efectivoDesdeUtc;
}
