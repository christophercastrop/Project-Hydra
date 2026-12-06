using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Comunicaciones;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Comunicaciones.Queries.ObtenerSugerenciasVisitaCorreoPendientes;

/// <summary>
/// Fase F: sugerencias de visita detectadas por IA (correo o WhatsApp, ver
/// <see cref="Conversacion.Canal"/>) todavía sin resolver — el punto de
/// entrada que la Bandeja del gestor usa para saber si hay una "visita
/// sorpresa" pendiente de confirmar, sin tener que abrir /comunicaciones.
/// </summary>
[AreaDelEncargo("Comunicaciones")]
public record ObtenerSugerenciasVisitaCorreoPendientesQuery : IRequest<IReadOnlyList<SugerenciaVisitaCorreoPendienteDto>>;

/// <param name="ClienteId">Cliente del Centro detectado — null cuando la IA no pudo resolver un Centro. Alimenta la agrupación "por situación" del rediseño de Inicio (hallazgo P-03 de la auditoría de producto 2026-08-16).</param>
public record SugerenciaVisitaCorreoPendienteDto(
    Guid Id, Guid? CentroId, string? CentroNombre, DateOnly? FechaInicioSugerida, string Resumen, CanalConversacion Canal,
    DateTime CreadaEnUtc, Guid? ClienteId = null, string? ClienteNombre = null);

public class ObtenerSugerenciasVisitaCorreoPendientesQueryHandler(
    IComunicacionesQueryContext comunicacionesContext, ICentrosQueryContext centrosContext, IEmpresasQueryContext empresasContext,
    IAlcanceDatosService alcanceDatos)
    : IRequestHandler<ObtenerSugerenciasVisitaCorreoPendientesQuery, IReadOnlyList<SugerenciaVisitaCorreoPendienteDto>>
{
    public async Task<IReadOnlyList<SugerenciaVisitaCorreoPendienteDto>> Handle(
        ObtenerSugerenciasVisitaCorreoPendientesQuery request, CancellationToken cancellationToken) =>
        await CalcularAsync(await alcanceDatos.ObtenerCentroIdsVisiblesAsync(cancellationToken),
            aplicarVisibilidadDeSesion: true, cancellationToken);

    /// <summary>
    /// Entrada del trabajo de fondo, que no tiene sesión de usuario. Con <paramref name="centroIdsVisibles"/>
    /// a <c>null</c> lee el Tenant entero, acotado por <see cref="AmbitoTenantExplicito"/> y RLS,
    /// incluidas las sugerencias sin Centro resuelto.
    /// </summary>
    public Task<IReadOnlyList<SugerenciaVisitaCorreoPendienteDto>> CalcularAsync(
        IReadOnlyList<Guid>? centroIdsVisibles, CancellationToken cancellationToken) =>
        CalcularAsync(centroIdsVisibles, aplicarVisibilidadDeSesion: false, cancellationToken);

    private async Task<IReadOnlyList<SugerenciaVisitaCorreoPendienteDto>> CalcularAsync(
        IReadOnlyList<Guid>? centroIdsVisibles, bool aplicarVisibilidadDeSesion, CancellationToken cancellationToken)
    {
        var consulta =
            from sugerencia in comunicacionesContext.SugerenciasVisitaCorreo
            where !sugerencia.Resuelta
            join mensaje in comunicacionesContext.Mensajes on sugerencia.MensajeId equals mensaje.Id
            join conversacion in comunicacionesContext.Conversaciones on mensaje.ConversacionId equals conversacion.Id
            select new { sugerencia, conversacion };

        // Sin Centro resuelto no hay forma de acotar por cartera — se
        // excluye en vez de mostrarla a todo el mundo (fail closed, mismo
        // criterio que el resto del alcance de datos).
        if (centroIdsVisibles is not null)
            consulta = consulta.Where(x => x.sugerencia.CentroId != null && centroIdsVisibles.Contains(x.sugerencia.CentroId.Value));

        var pendientes = await consulta.ToListAsync(cancellationToken);
        if (aplicarVisibilidadDeSesion)
        {
            // shortcut: una comprobación por conversación candidata, agrupar las comprobaciones de buzón si crece el volumen de pendientes
            var conversacionesVisibles = new HashSet<Guid>();
            foreach (var conversacion in pendientes.Select(p => p.conversacion).DistinctBy(c => c.Id))
            {
                if (await alcanceDatos.ConversacionVisibleAsync(conversacion, cancellationToken))
                    conversacionesVisibles.Add(conversacion.Id);
            }

            pendientes.RemoveAll(p => !conversacionesVisibles.Contains(p.conversacion.Id));
        }

        if (pendientes.Count == 0) return [];

        var centroIds = pendientes.Where(p => p.sugerencia.CentroId is not null).Select(p => p.sugerencia.CentroId!.Value).Distinct().ToList();
        var centros = await NombreYClienteDeCentros.LeerAsync(centrosContext, empresasContext, centroIds, cancellationToken);

        return pendientes
            .Select(p =>
            {
                var centro = p.sugerencia.CentroId is { } centroId && centros.TryGetValue(centroId, out var c) ? c : null;

                return new SugerenciaVisitaCorreoPendienteDto(
                    p.sugerencia.Id,
                    aplicarVisibilidadDeSesion && centro is null ? null : p.sugerencia.CentroId,
                    centro?.Nombre,
                    p.sugerencia.FechaInicioSugerida,
                    p.sugerencia.Resumen,
                    p.conversacion.Canal,
                    p.sugerencia.CreadaEnUtc,
                    ClienteId: centro?.ClienteId,
                    ClienteNombre: centro?.ClienteNombre);
            })
            .ToList();
    }
}
