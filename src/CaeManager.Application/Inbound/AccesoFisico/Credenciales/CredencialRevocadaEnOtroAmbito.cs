using System.Text.Json.Serialization;
using CaeManager.Application.BandejaSalida;

namespace CaeManager.Application.Inbound.AccesoFisico.Credenciales;

/// <summary>Un hecho por contrato sostenedor fuera del ámbito efectivo de quien revoca. Sin datos del Trabajador.</summary>
public sealed record CredencialRevocadaEnOtroAmbito(
    Guid CredencialId, Guid ContratoAccesoId, Guid RevocadaPorUsuarioId) : IEventoDominio
{
    public const string TipoEstable = "Inbound.CredencialRevocadaEnOtroAmbito";

    [JsonIgnore]
    public string Tipo => TipoEstable;

    [JsonIgnore]
    public short VersionEsquema => 1;

    [JsonIgnore]
    public Guid AgregadoId => CredencialId;

    [JsonIgnore]
    public string ClaveIdempotencia => $"{CredencialId:D}/{ContratoAccesoId:D}";
}
