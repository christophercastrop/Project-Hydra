using System.Text.Json;
using System.Text.Json.Serialization;
using CaeManager.Application.BandejaSalida;

namespace CaeManager.Application.Inbound.ContratosAcceso.Cumplimiento;

/// <summary>Invalidación del estado del contrato del Tenant TCE. Solo referencias, también para los veredictos de salud.</summary>
public sealed record RecalcularCumplimientoInbound(Guid ContratoAccesoId, [property: JsonIgnore] string Clave,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? EvidenciaId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTime? InstanteVeredictoUtc = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateOnly? FechaEfectiva = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Aceptada = null) : IEventoDominio
{
    public const string TipoEstable = "Inbound.RecalcularCumplimiento";
    public const string TipoPorVeredicto = "Inbound.RecalcularCumplimientoPorVeredicto";
    [JsonIgnore] public string Tipo => EvidenciaId.HasValue ? TipoPorVeredicto : TipoEstable;
    [JsonIgnore] public short VersionEsquema => EvidenciaId.HasValue ? (short)2 : (short)1;
    [JsonIgnore] public Guid AgregadoId => ContratoAccesoId;
    [JsonIgnore] public string ClaveIdempotencia => Clave;

    internal static RecalcularCumplimientoInbound? Leer(string payload) =>
        JsonSerializer.Deserialize<RecalcularCumplimientoInbound>(payload);
}
