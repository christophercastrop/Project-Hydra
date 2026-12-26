using System.Text.Json;
using CaeManager.Application.Auditoria;
using CaeManager.Application.Common;
using CaeManager.Domain.Asignaciones;
using CaeManager.Domain.Trabajadores;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Asignaciones;

/// <summary>
/// Quién puede deshacer una baja y hasta cuándo (decisión de Chris, 2026-12-26): solo quien la dio y en los ocho segundos
/// siguientes. La Asignación guarda la fecha de baja como día, sin instante ni autor; los dos salen de la fila de auditoría
/// que se confirma en la misma transacción que la baja. Sin esa fila, o sin persona identificada, no se deshace.
/// </summary>
public interface IPlazoParaDeshacerBajaService
{
    /// <param name="pedidoUtc">Cuándo se pidió deshacer. Se toma al recibir la petición, para que esperar el candado no gaste el plazo.</param>
    Task<bool> EstaAbiertoAsync(Asignacion asignacion, DateTime pedidoUtc, CancellationToken cancellationToken = default);
}

public class PlazoParaDeshacerBajaService(
    IAuditoriaQueryContext auditoria, IActorAuditoria actorAuditoria, ITrabajadorRepository trabajadores)
    : IPlazoParaDeshacerBajaService
{
    public static readonly TimeSpan Duracion = TimeSpan.FromSeconds(8);

    public async Task<bool> EstaAbiertoAsync(
        Asignacion asignacion, DateTime pedidoUtc, CancellationToken cancellationToken = default)
    {
        var actor = await actorAuditoria.ObtenerAsync();
        if (actor.ResolverTipoActor() != TipoActor.Persona || actor.ActorRealUsuarioId is not { } actorReal)
            return false;

        var desde = pedidoUtc - Duracion;
        var recientes = await auditoria.RegistrosAuditoria
            .Where(r => r.EntidadTipo == nameof(Asignacion) && r.EntidadId == asignacion.Id && r.FechaUtc >= desde)
            .OrderByDescending(r => r.FechaUtc)
            .Select(r => new { r.UsuarioId, r.ActorRealUsuarioId, r.FechaUtc, r.DatosDespues })
            .ToListAsync(cancellationToken);

        // Manda el último cambio de la fecha de baja: si después hubo una reapertura y otra baja, cuenta la nueva.
        var baja = recientes.FirstOrDefault(r => FechaBajaEn(r.DatosDespues) is not null);
        if (baja is null
            || FechaBajaEn(baja.DatosDespues)!.Value.ValueKind == JsonValueKind.Null
            || baja.FechaUtc > pedidoUtc
            || baja.ActorRealUsuarioId != actorReal
            || baja.UsuarioId != (actor.UsuarioSimuladoId ?? actorReal))
            return false;

        // Enviar al Trabajador a la papelera también cierra sus Asignaciones: mientras siga allí no se reabre ninguna.
        return await trabajadores.ObtenerPorIdAsync(asignacion.TrabajadorId, cancellationToken) is not null;
    }

    private static JsonElement? FechaBajaEn(string? datos)
    {
        if (datos is null) return null;

        using var documento = JsonDocument.Parse(datos);
        return documento.RootElement.TryGetProperty(nameof(Asignacion.FechaBaja), out var valor) ? valor.Clone() : null;
    }
}
