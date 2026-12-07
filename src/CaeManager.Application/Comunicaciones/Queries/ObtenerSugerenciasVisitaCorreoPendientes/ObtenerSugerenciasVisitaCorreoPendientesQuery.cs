using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Comunicaciones;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Comunicaciones.Queries.ObtenerSugerenciasVisitaCorreoPendientes;

/// <summary>
/// Sugerencias de Visita pendientes de Mi trabajo y de la Bandeja del Gestor CAE. El usuario debe poder
/// ver la conversación de origen (correo o WhatsApp) y cumplir el filtro de cartera de Centros.
/// </summary>
[AreaDelEncargo("Comunicaciones")]
public record ObtenerSugerenciasVisitaCorreoPendientesQuery : IRequest<IReadOnlyList<SugerenciaVisitaCorreoPendienteDto>>;

/// <param name="ClienteId">Cliente empresarial del Centro detectado, o null si no se ha podido identificar. Alimenta la agrupación por situación de Inicio.</param>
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
            comprobarVisibilidadConversacion: true, cancellationToken);

    /// <summary>
    /// Calcula las sugerencias para el trabajo de fondo sin sesión de usuario. Con <paramref name="centroIdsVisibles"/>
    /// a <c>null</c> incluye también las sugerencias sin Centro resuelto, dentro del Tenant acotado por
    /// <see cref="AmbitoTenantExplicito"/> y por RLS. Las peticiones de usuario pasan por <see cref="Handle"/>.
    /// </summary>
    public Task<IReadOnlyList<SugerenciaVisitaCorreoPendienteDto>> CalcularAsync(
        IReadOnlyList<Guid>? centroIdsVisibles, CancellationToken cancellationToken) =>
        CalcularAsync(centroIdsVisibles, comprobarVisibilidadConversacion: false, cancellationToken);

    private async Task<IReadOnlyList<SugerenciaVisitaCorreoPendienteDto>> CalcularAsync(
        IReadOnlyList<Guid>? centroIdsVisibles, bool comprobarVisibilidadConversacion, CancellationToken cancellationToken)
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
        if (comprobarVisibilidadConversacion)
        {
            var conversacionesVisibles = new HashSet<Guid>();
            // shortcut: una comprobación por conversación con sugerencias pendientes, agrupar las lecturas si el volumen de Mi trabajo lo exige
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
                    p.sugerencia.CentroId,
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
