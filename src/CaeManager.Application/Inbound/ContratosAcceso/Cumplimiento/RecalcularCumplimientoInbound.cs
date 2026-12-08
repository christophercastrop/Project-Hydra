using System.Text.Json.Serialization;
using CaeManager.Application.BandejaSalida;

namespace CaeManager.Application.Inbound.ContratosAcceso.Cumplimiento;

/// <summary>Invalidación del estado del contrato del Tenant TCE. Solo referencias, también para los veredictos de salud.</summary>
public sealed record RecalcularCumplimientoInbound(Guid ContratoAccesoId, [property: JsonIgnore] string Clave,
    [property: JsonIgnore] bool PorVeredicto = false) : IEventoDominio
{
    public const string TipoEstable = "Inbound.RecalcularCumplimiento";
    public const string TipoPorVeredicto = "Inbound.RecalcularCumplimientoPorVeredicto";
    [JsonIgnore] public string Tipo => PorVeredicto ? TipoPorVeredicto : TipoEstable;
    [JsonIgnore] public short VersionEsquema => 1;
    [JsonIgnore] public Guid AgregadoId => ContratoAccesoId;
    [JsonIgnore] public string ClaveIdempotencia => Clave;
}
