using System.Text.Json;
using System.Text.Json.Serialization;
using CaeManager.Application.BandejaSalida;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.EvidenciasInbound;

namespace CaeManager.Application.Inbound.ContratosAcceso.Cumplimiento;

/// <summary>
/// Invalidación del estado del contrato del Tenant TCE. La versión 1 solo lleva la referencia al contrato, y así siguen los
/// veredictos de salud o de sensibilidad desconocida. La versión 2, para las evidencias clasificadas sin datos de salud, añade la referencia
/// a la evidencia, el instante del veredicto, su fecha efectiva y si la deja aceptada, para fechar el historial con ese día
/// cuando el veredicto degrada; una acreditación procesada después de su día se fecha el día de proceso (solo degradar, #393).
/// </summary>
public sealed record RecalcularCumplimientoInbound(Guid ContratoAccesoId, [property: JsonIgnore] string Clave,
    [property: JsonIgnore] bool PorVeredicto = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? EvidenciaId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTime? InstanteVeredictoUtc = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateOnly? FechaEfectiva = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Aceptada = null) : IEventoDominio
{
    public const string TipoEstable = "Inbound.RecalcularCumplimiento";
    public const string TipoPorVeredicto = "Inbound.RecalcularCumplimientoPorVeredicto";
    [JsonIgnore] public string Tipo => PorVeredicto || EvidenciaId.HasValue ? TipoPorVeredicto : TipoEstable;
    [JsonIgnore] public short VersionEsquema => EvidenciaId.HasValue ? (short)2 : (short)1;
    [JsonIgnore] public Guid AgregadoId => ContratoAccesoId;
    [JsonIgnore] public string ClaveIdempotencia => Clave;

    /// <summary>Aviso del veredicto vigente. Solo publica su detalle si la sensibilidad del tipo está determinada y excluye salud.</summary>
    public static RecalcularCumplimientoInbound PorVeredictoDe(
        Guid contratoId, string clave, EvidenciaInbound evidencia, SensibilidadDocumental? sensibilidad)
    {
        var aviso = new RecalcularCumplimientoInbound(contratoId, clave, PorVeredicto: true);
        if (evidencia.SoloConclusionAptitud || !AdmiteDetalleDelVeredicto(sensibilidad))
            return aviso;

        var aceptada = EvidenciasInboundProyeccion.EstaAceptada(evidencia);
        var instante = aceptada ? evidencia.ValidadaEnUtc : evidencia.RechazadaEnUtc!.Value;
        return aviso with
        {
            EvidenciaId = evidencia.Id,
            InstanteVeredictoUtc = instante,
            FechaEfectiva = DiaDeNegocio.De(instante),
            Aceptada = aceptada
        };
    }

    internal static bool AdmiteDetalleDelVeredicto(SensibilidadDocumental? sensibilidad) =>
        sensibilidad is SensibilidadDocumental.SinDatosPersonales or SensibilidadDocumental.DatosPersonales;

    internal static RecalcularCumplimientoInbound? Leer(string payload) =>
        JsonSerializer.Deserialize<RecalcularCumplimientoInbound>(payload);
}
