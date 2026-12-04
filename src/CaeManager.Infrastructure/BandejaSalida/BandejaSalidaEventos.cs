using System.Text.Json;
using CaeManager.Application.BandejaSalida;
using CaeManager.Domain.BandejaSalida;
using CaeManager.Infrastructure.Persistence;

namespace CaeManager.Infrastructure.BandejaSalida;

/// <summary>
/// Añade el hecho al <see cref="CaeManagerDbContext"/> del scope, el mismo que usa el comando: lo confirma su
/// <c>SaveChangesAsync</c>, junto con el cambio de dominio, en una sola transacción. No guarda por su cuenta.
/// </summary>
public sealed class BandejaSalidaEventos(CaeManagerDbContext dbContext, TimeProvider reloj) : IBandejaSalidaEventos
{
    // Fijas y explícitas: el payload es un contrato versionado por tipo, y no puede cambiar por una opción por defecto.
    private static readonly JsonSerializerOptions OpcionesPayload = new(JsonSerializerDefaults.General);

    public void Registrar(IEventoDominio evento)
    {
        ArgumentNullException.ThrowIfNull(evento);

        // Por el tipo real, no por la interfaz: con la interfaz saldrían sus cuatro propiedades y ninguna del hecho.
        var payload = JsonSerializer.Serialize(evento, evento.GetType(), OpcionesPayload);

        dbContext.EventosBandejaSalida.Add(EventoBandejaSalida.Registrar(
            evento.Tipo, evento.VersionEsquema, evento.AgregadoId, payload, evento.ClaveIdempotencia,
            reloj.GetUtcNow().UtcDateTime));
    }
}
