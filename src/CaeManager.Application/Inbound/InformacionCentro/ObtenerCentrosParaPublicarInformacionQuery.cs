using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Tenants.Encargo;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.InformacionCentro;

/// <summary>Un Centro en el que el actor puede publicar Información del Centro.</summary>
public sealed record CentroParaPublicarInformacionDto(Guid Id, string Nombre);

/// <summary>
/// Los Centros en los que el actor puede publicar Información del Centro (tarjeta 15, «Añadir documento»), con el mismo
/// criterio que <see cref="PublicarInformacionCentroCommandHandler"/>: la capacidad Gestionar del lado del Tenant TCE y el
/// Centro dentro del alcance de gestión (<see cref="AlcanceDatosServiceExtensions.CentroParaGestionVisibleAsync"/>). Es una
/// petición de Inbound, así que <see cref="AmbitoPeticionInbound"/> está abierto y el Gestor CAE de un Operador CAE externo
/// con papel Inbound ve los Centros que su Asignación de Operación Inbound le da; el selector del Núcleo
/// (<c>ObtenerCentrosParaSelectorQuery</c>) corre con el ámbito cerrado y para él no hay ninguno (Codex, ronda 1 de la
/// PR 3 de B-29). Sin la capacidad responde null: la pantalla no ofrece la publicación.
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public record ObtenerCentrosParaPublicarInformacionQuery : IRequest<IReadOnlyList<CentroParaPublicarInformacionDto>?>;

public class ObtenerCentrosParaPublicarInformacionQueryHandler(
    IAutorizacionInbound autorizacionInbound,
    IAlcanceDatosService alcanceDatos,
    ICentrosQueryContext centrosContext)
    : IRequestHandler<ObtenerCentrosParaPublicarInformacionQuery, IReadOnlyList<CentroParaPublicarInformacionDto>?>
{
    public async Task<IReadOnlyList<CentroParaPublicarInformacionDto>?> Handle(
        ObtenerCentrosParaPublicarInformacionQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return null;

        var ids = await alcanceDatos.ObtenerCentroIdsParaGestionAsync(cancellationToken);
        var centros = await centrosContext.Centros
            .Where(c => !c.EstaEliminado)
            .Where(c => ids == null || ids.Contains(c.Id))
            .Select(c => new CentroParaPublicarInformacionDto(c.Id, c.Nombre))
            .ToListAsync(cancellationToken);

        // El criterio exacto del Command, Centro a Centro (la lista de gestión ya está memoizada por petición).
        var publicables = new List<CentroParaPublicarInformacionDto>(centros.Count);
        foreach (var centro in centros)
        {
            if (await alcanceDatos.CentroParaGestionVisibleAsync(centro.Id, cancellationToken))
                publicables.Add(centro);
        }

        return publicables.OrderBy(c => c.Nombre, StringComparer.CurrentCultureIgnoreCase).ToList();
    }
}
