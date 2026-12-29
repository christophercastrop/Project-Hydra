using System.Text.Json;
using System.Text.Json.Serialization;
using CaeManager.Application.BandejaSalida;
using CaeManager.Domain.Inbound.CoordinacionPreventiva;

namespace CaeManager.Application.Inbound.AccesoFisico.Presentes;

/// <summary>Los avisos de Inbound validan sus identificadores antes de preparar un efecto.</summary>
public interface IAvisoInbound : IEventoDominio
{
    bool DatosValidos();
}

public abstract class SuscriptorAvisoInbound<TAviso> : ISuscriptorEventoBandejaSalida where TAviso : class, IAvisoInbound
{
    public abstract string Nombre { get; }
    public abstract bool Atiende(string tipo);
    protected abstract string ErrorDeEvento { get; }
    protected abstract Task<DateTime> PrepararAsync(Guid eventoId, TAviso hecho, CancellationToken cancellationToken);

    public async Task<DateTime> ProcesarAsync(EventoBandejaSalidaLeido evento, CancellationToken cancellationToken)
    {
        if (!Atiende(evento.Tipo) || evento.VersionEsquema != 1 || evento.Id == Guid.Empty
            || JsonSerializer.Deserialize<TAviso>(evento.Payload) is not { } hecho
            || hecho.AgregadoId == Guid.Empty || hecho.AgregadoId != evento.AgregadoId || !hecho.DatosValidos())
            throw new InvalidOperationException(ErrorDeEvento);
        return await PrepararAsync(evento.Id, hecho, cancellationToken);
    }
}

public sealed record AvisoSucesoSolicitado(Guid SucesoId, Guid CambioConfiguracionId, MotivoAvisoSuceso Motivo)
    : IAvisoInbound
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

    bool IAvisoInbound.DatosValidos() => CambioConfiguracionId != Guid.Empty && Enum.IsDefined(Motivo);
}

public interface IPropuestasAvisoSuceso
{
    Task PrepararAsync(Guid eventoId, AvisoSucesoSolicitado hecho, DateTime ahoraUtc, CancellationToken ct);
}

/// <summary>C-5 solo prepara propuestas internas. Ningún modo envía avisos o cambia el acceso.</summary>
public sealed class SuscriptorAvisosSuceso(IPropuestasAvisoSuceso propuestas, TimeProvider reloj)
    : SuscriptorAvisoInbound<AvisoSucesoSolicitado>
{
    public override string Nombre => "Inbound.PropuestasAvisoSuceso";
    public override bool Atiende(string tipo) => tipo == AvisoSucesoSolicitado.TipoEstable;
    protected override string ErrorDeEvento => "El evento de aviso de suceso no es válido.";

    protected override async Task<DateTime> PrepararAsync(Guid eventoId, AvisoSucesoSolicitado hecho, CancellationToken cancellationToken)
    {
        var ahora = reloj.GetUtcNow().UtcDateTime;
        await propuestas.PrepararAsync(eventoId, hecho, ahora, cancellationToken);
        return ahora;
    }
}
