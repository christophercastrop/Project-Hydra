using CaeManager.Application.Centros;
using CaeManager.Application.Centros.Queries.ObtenerCentrosParaSelector;
using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Requisitos.Commands.CrearPlantillaRequisitos;
using CaeManager.Application.Tenants.Encargo;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.InformacionCentro;

/// <summary>
/// Referencias de plantillas y asignación a portería. Ambas escrituras sobre Centros usan la misma lista de gestión
/// que la publicación de información. En plantillas, el filtro de altas se aplica después de resolver los nombres.
/// Sin papel Inbound, la asignación a portería conserva el selector del Núcleo salvo que falte
/// <see cref="CapacidadInbound.GestionarInbound"/>. En ese caso la lista queda vacía porque el comando ya deniega la asignación.
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public sealed record ObtenerCentrosParaGestionInboundQuery : IRequest<IReadOnlyList<CentroSelectorDto>>;

public sealed class ObtenerCentrosParaGestionInboundQueryHandler(
    IAutorizacionInbound autorizacion, ICurrentUserService usuario, ISender mediador,
    ICentrosQueryContext centrosContext, IEmpresasQueryContext empresasContext, IAlcanceDatosService alcanceDatos)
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

        // La plantilla exige EsCritico informado incluso sin recorte de cartera. Solo se acotan los
        // Clientes empresariales ofrecidos como referencia, nunca la lista de Centros gestionables.
        var cartera = await alcanceDatos.ClientesEmpresarialesVisiblesAsync(cancellationToken);
        var clientes = empresasContext.ClientesEmpresarialesParaPlantillas();
        if (cartera is not null)
            clientes = clientes.Where(e => cartera.Contains(e.Id));

        var ids = centros.Select(c => c.Id).ToList();
        var pares = await centrosContext.Centros.Where(c => ids.Contains(c.Id))
            .ConSuClienteEmpresarial(clientes)
            .ToDictionaryAsync(p => p.CentroId, cancellationToken);
        return centros.Select(c => pares.TryGetValue(c.Id, out var par)
                ? new CentroSelectorDto(c.Id, c.Nombre, par.RazonSocialClienteEmpresarial, string.Empty, par.ClienteEmpresarialId)
                : new CentroSelectorDto(c.Id, c.Nombre, string.Empty, string.Empty))
            .OrderBy(c => c.ClienteRazonSocial).ThenBy(c => c.Nombre).ToList();
    }
}
