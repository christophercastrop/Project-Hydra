using System.Text.Json;
using System.Text.Json.Serialization;
using CaeManager.Application.BandejaSalida;
using CaeManager.Domain.Inbound.CoordinacionPreventiva;

namespace CaeManager.Application.Inbound.AccesoFisico.Presentes;

public sealed record AvisoSucesoSolicitado(Guid SucesoId, Guid CambioConfiguracionId, MotivoAvisoSuceso Motivo)
    : IEventoDominio
{
    public const string TipoEstable = "Inbound.AvisoSucesoSolicitado";

    [JsonIgnore]
    public string Tipo => TipoEstable;
    [JsonIgnore]
    public short VersionEsquema => 1;
    [JsonIgnore]
    public Guid AgregadoId => SucesoId;
    [JsonIgnore]
    public string ClaveIdempotencia => $"{SucesoId:N}:{(int)Motivo}";
}

public interface IPropuestasAvisoSuceso
{
    Task PrepararAsync(Guid eventoId, AvisoSucesoSolicitado hecho, DateTime ahoraUtc, CancellationToken ct);
}

/// <summary>C-5 solo prepara propuestas internas. Ningún modo envía avisos o cambia el acceso.</summary>
public sealed class SuscriptorAvisosSuceso(IPropuestasAvisoSuceso propuestas, TimeProvider reloj)
    : ISuscriptorEventoBandejaSalida
{
    public string Nombre => "Inbound.PropuestasAvisoSuceso";
    public bool Atiende(string tipo) => tipo == AvisoSucesoSolicitado.TipoEstable;

    public async Task<DateTime> ProcesarAsync(EventoBandejaSalidaLeido evento, CancellationToken cancellationToken)
    {
        if (!Atiende(evento.Tipo) || evento.VersionEsquema != 1 || evento.Id == Guid.Empty
            || JsonSerializer.Deserialize<AvisoSucesoSolicitado>(evento.Payload) is not { } hecho
            || hecho.SucesoId == Guid.Empty || hecho.SucesoId != evento.AgregadoId
            || hecho.CambioConfiguracionId == Guid.Empty || !Enum.IsDefined(hecho.Motivo))
            throw new InvalidOperationException("El evento de aviso de suceso no es válido.");
        var ahora = reloj.GetUtcNow().UtcDateTime;
        await propuestas.PrepararAsync(evento.Id, hecho, ahora, cancellationToken);
        return ahora;
    }
}
