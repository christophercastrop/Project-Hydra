using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Common;

namespace CaeManager.Domain.Inbound.EvidenciasInbound;

/// <summary>Una abstención no equivale a un rechazo ni a un acierto.</summary>
public enum PropuestaValidacionInbound { Abstenerse, Validar, Rechazar, Incompleto }

public enum MotivoCotejoSombra
{
    SinLectura, OtroOriginal, AnalisisPosterior, PerfilNoCompatible, FirmaInsuficiente, DatosSinConfirmar,
    FechaNoCoincidente, FueraDeVigencia, PeriodoNoCoincidente, CriteriosPendientes, Coincidencia, PropuestaModelo
}

/// <summary>Versión de las reglas y del criterio efectivo, también cuando no interviene IA.</summary>
public sealed record MetodoValidacionInbound(string VersionReglas, string? Modelo = null, string? VersionPrompt = null);

/// <summary>Primera aparición de una variante de propuesta en el Tenant TCE. El reloj de la base fija el instante.</summary>
public sealed class ObservacionSombraInbound : EntidadConTenant, IPropiedadesSensiblesAuditoria
{
    public const int LongitudVersion = 128;

    IReadOnlyCollection<string> IPropiedadesSensiblesAuditoria.PropiedadesSensiblesAuditoria =>
        [nameof(HuellaOriginalSha256)];

    public Guid ContratoAccesoId { get; private set; }
    public Guid TenantOrigenId { get; private set; }
    public Guid DocumentoOrigenId { get; private set; }
    public Guid TipoDocumentoId { get; private set; }
    public string HuellaOriginalSha256 { get; private set; } = null!;
    public DateOnly FechaEmision { get; private set; }
    public DateOnly? FechaVencimiento { get; private set; }
    public string VersionReglas { get; private set; } = null!;
    public string? Modelo { get; private set; }
    public string? VersionPrompt { get; private set; }
    public DateTime PropuestaEnUtc { get; private set; }
    public PropuestaValidacionInbound Propuesta { get; private set; }
    public MotivoCotejoSombra Motivo { get; private set; }
    public bool OcultaAlGestorCae { get; private set; }

    private ObservacionSombraInbound() { }

    public static ObservacionSombraInbound Crear(VeredictoInbound.Objeto original, MetodoValidacionInbound metodo,
        PropuestaValidacionInbound propuesta, MotivoCotejoSombra motivo, bool ocultaAlGestorCae)
    {
        ArgumentNullException.ThrowIfNull(original);
        ArgumentNullException.ThrowIfNull(metodo);
        if (original.ContratoAccesoId == Guid.Empty || original.TenantOrigenId == Guid.Empty
            || original.DocumentoOrigenId == Guid.Empty || original.TipoDocumentoId == Guid.Empty
            || !EvidenciaInbound.EsHuellaSha256(original.HuellaOriginalSha256))
            throw new ArgumentException("El original debe estar identificado y tener huella.", nameof(original));

        if (!VersionValida(metodo.VersionReglas)
            || (metodo.Modelo is not null || metodo.VersionPrompt is not null)
                && (!VersionValida(metodo.Modelo) || !VersionValida(metodo.VersionPrompt)))
            throw new ArgumentException("El método requiere reglas y, si usa IA, modelo y versión del prompt.", nameof(metodo));

        if (!Enum.IsDefined(propuesta) || !Enum.IsDefined(motivo)
            || (metodo.Modelo is not null) != (motivo == MotivoCotejoSombra.PropuestaModelo)
            || metodo.Modelo is null && propuesta != (motivo == MotivoCotejoSombra.Coincidencia
                ? PropuestaValidacionInbound.Validar : PropuestaValidacionInbound.Abstenerse))
            throw new ArgumentException("La propuesta no corresponde al método y al motivo.", nameof(propuesta));

        return new ObservacionSombraInbound
        {
            ContratoAccesoId = original.ContratoAccesoId,
            TenantOrigenId = original.TenantOrigenId,
            DocumentoOrigenId = original.DocumentoOrigenId,
            TipoDocumentoId = original.TipoDocumentoId,
            HuellaOriginalSha256 = original.HuellaOriginalSha256!,
            FechaEmision = original.FechaEmision,
            FechaVencimiento = original.FechaVencimiento,
            VersionReglas = metodo.VersionReglas,
            Modelo = metodo.Modelo,
            VersionPrompt = metodo.VersionPrompt,
            Propuesta = propuesta,
            Motivo = motivo,
            OcultaAlGestorCae = ocultaAlGestorCae
        };
    }

    private static bool VersionValida(string? valor) => valor is { Length: > 0 and <= LongitudVersion }
        && valor.All(c => c is >= '!' and <= '~');
}
