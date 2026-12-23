using CaeManager.Application.Comercial.LineaOutbound;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Comunicaciones.Deteccion;
using CaeManager.Application.Plataforma;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CaeManager.Infrastructure.Comunicaciones;

/// <summary>
/// Calcula el alcance de cada Coordinador CAE con <see cref="AlcanceDatosService"/>, la misma clase que decide su bandeja: la
/// regla no se repite aquí. Solo vale para cuentas del Tenant activo, que es de donde salen los destinatarios.
/// En la ingesta no hay petición que acote un Tenant solo Inbound a los hilos con sus Empresas contratistas, así que se
/// acota aquí, igual que al leer.
/// </summary>
public sealed class CoordinadoresQueVenConversacion(
    CaeManagerDbContext dbContext, ITenantActual tenantActual, ITenantSoloInbound tenantSoloInbound,
    ILogger<CoordinadoresQueVenConversacion> logger) : ICoordinadoresQueVenConversacion
{
    public async Task<IReadOnlyList<Guid>> FiltrarAsync(
        Guid conversacionId, IReadOnlyCollection<Guid> coordinadores, CancellationToken cancellationToken)
    {
        if (coordinadores.Count == 0 || tenantActual.TenantId is not { } tenantId) return [];
        if (await ConversacionQueSeGuardaraAsync(conversacionId, cancellationToken) is not { } conversacion) return [];

        var soloInbound = await tenantSoloInbound.EsSoloInboundAsync(tenantId, cancellationToken);
        using var ambito = AmbitoComunicacionesSoloInbound.Fijar(AmbitoComunicacionesSoloInbound.Activo || soloInbound);

        var queLaVen = new List<Guid>();
        foreach (var coordinador in coordinadores)
        {
            var alcance = new AlcanceDatosService(
                dbContext, new SesionDelCoordinador(coordinador, tenantId), tenantActual, new SesionPrivilegiadaAusente());
            try
            {
                if (await alcance.ConversacionVisibleAsync(conversacion, cancellationToken)) queLaVen.Add(coordinador);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                // Sin alcance no hay aviso para esta persona, pero el fallo no deja sin él a las demás.
                logger.LogWarning(
                    "No se pudo calcular si el Coordinador CAE {CoordinadorId} ve la conversación {ConversacionId}; no recibe el aviso. {Diagnostico}",
                    coordinador, conversacionId, DiagnosticoExcepcion.Describir(ex));
            }
        }

        return queLaVen;
    }

    /// <summary>
    /// En la ingesta la conversación puede ser nueva o llevar cambios sin guardar, que se guardan con el aviso (si está
    /// atrasada, el control de versión frena los dos). Si no tiene cambios se lee de la base: la rastreada puede ser anterior
    /// a una reasignación.
    /// </summary>
    private async Task<Conversacion?> ConversacionQueSeGuardaraAsync(Guid conversacionId, CancellationToken cancellationToken) =>
        dbContext.ChangeTracker.Entries<Conversacion>()
            .FirstOrDefault(e => e.Entity.Id == conversacionId && e.State is EntityState.Added or EntityState.Modified)?.Entity
        ?? await dbContext.Conversaciones.AsNoTracking().FirstOrDefaultAsync(c => c.Id == conversacionId, cancellationToken);

    /// <summary>El Coordinador CAE en su Tenant de origen, sin operación delegada: su cartera y la de su equipo.</summary>
    private sealed class SesionDelCoordinador(Guid usuarioId, Guid tenantId) : ICurrentUserService
    {
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(usuarioId);
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>(Roles.CoordinadorCae);
        public Task<string?> ObtenerRolOrigenAsync() => ObtenerRolEfectivoAsync();
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(tenantId);
        public Task<PapelActivo> ObtenerPapelActivoAsync() => Task.FromResult(PapelActivo.TenantDeOrigen);
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(false);
    }
}
