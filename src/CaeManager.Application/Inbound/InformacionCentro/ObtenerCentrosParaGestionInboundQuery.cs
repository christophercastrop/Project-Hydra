using CaeManager.Application.Centros;
using CaeManager.Application.Centros.Queries.ObtenerCentrosParaSelector;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Tenants.Encargo;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.InformacionCentro;

/// <summary>Datos de presentación de los Centros ya autorizados, sin decidir qué Centros se ofrecen.</summary>
public interface IRotulosCentrosQueryContext
{
    IQueryable<CentroConClienteEmpresarial> ConClienteEmpresarial(
        IReadOnlyList<Guid> centros, IReadOnlyList<Guid>? clientesEmpresariales);
}

/// <summary>
/// Referencias de plantillas y asignación a portería. Ambas escrituras sobre Centros usan la misma lista de gestión
/// que la publicación de información. En plantillas, el filtro de altas se aplica después de resolver los nombres.
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public sealed record ObtenerCentrosParaGestionInboundQuery : IRequest<IReadOnlyList<CentroSelectorDto>>;

public sealed class ObtenerCentrosParaGestionInboundQueryHandler(
    IAutorizacionInbound autorizacion, ICurrentUserService usuario, ISender mediador,
    IRotulosCentrosQueryContext rotulos, IAlcanceDatosService alcanceDatos)
    : IRequestHandler<ObtenerCentrosParaGestionInboundQuery, IReadOnlyList<CentroSelectorDto>>
{
    public async Task<IReadOnlyList<CentroSelectorDto>> Handle(
        ObtenerCentrosParaGestionInboundQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacion.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return [];

        // Con los demás papeles se conserva incluso la ordenación de la base de datos y los dos emparejamientos.
        if (await usuario.ObtenerPapelActivoAsync() != PapelActivo.Inbound)
            return await mediador.Send(new ObtenerCentrosParaSelectorQuery(), cancellationToken);

        var centros = await mediador.Send(new ObtenerCentrosParaPublicarInformacionQuery(), cancellationToken);
        if (centros is not { Count: > 0 })
            return [];

        // La cartera de Clientes empresariales limita los rótulos, nunca la lista de Centros gestionables.
        var cartera = await alcanceDatos.ClientesEmpresarialesVisiblesAsync(cancellationToken);
        var pares = await rotulos.ConClienteEmpresarial(centros.Select(c => c.Id).ToList(), cartera)
            .ToDictionaryAsync(p => p.CentroId, cancellationToken);
        return centros.Select(c => pares.TryGetValue(c.Id, out var par)
                ? new CentroSelectorDto(c.Id, c.Nombre, par.RazonSocialClienteEmpresarial, string.Empty, par.ClienteEmpresarialId)
                : new CentroSelectorDto(c.Id, c.Nombre, string.Empty, string.Empty))
            .OrderBy(c => c.ClienteRazonSocial).ThenBy(c => c.Nombre).ToList();
    }
}
