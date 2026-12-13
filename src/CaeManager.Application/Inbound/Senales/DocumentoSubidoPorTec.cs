using System.Text.Json.Serialization;
using CaeManager.Application.BandejaSalida;

namespace CaeManager.Application.Inbound.Senales;

/// <summary>Una referencia por versión nueva del Documento. Los destinatarios se calculan al entregar.</summary>
public sealed record DocumentoSubidoPorTec(Guid DocumentoId) : IEventoDominio
{
    public const string TipoEstable = "Inbound.DocumentoSubidoPorTec";
    [JsonIgnore] public string Tipo => TipoEstable;
    [JsonIgnore] public short VersionEsquema => 1;
    [JsonIgnore] public Guid AgregadoId => DocumentoId;
    [JsonIgnore] public string ClaveIdempotencia => DocumentoId.ToString("D");
}
