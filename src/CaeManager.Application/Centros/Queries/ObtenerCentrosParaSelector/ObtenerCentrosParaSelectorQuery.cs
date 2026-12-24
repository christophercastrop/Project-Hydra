using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Tenants.Encargo;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Centros.Queries.ObtenerCentrosParaSelector;

[AreaDelEncargo("Centros")]
public record ObtenerCentrosParaSelectorQuery(Guid? ClienteId = null, Guid? EmpresaId = null, bool ConContratistaPrincipal = false)
    : IRequest<IReadOnlyList<CentroSelectorDto>>;

/// <param name="ClienteId">
/// El Cliente empresarial del Centro. Opcional en el constructor para no obligar a los
/// llamadores que solo pintan nombres; la Query lo informa siempre.
/// </param>
public record CentroSelectorDto(Guid Id, string Nombre, string ClienteRazonSocial, string EmpresaRazonSocial, Guid ClienteEmpresarialId = default,
    Guid EmpresaId = default, Guid? ContratistaPrincipalId = null);

public class ObtenerCentrosParaSelectorQueryHandler(ICentrosQueryContext centrosContext, IEmpresasQueryContext empresasContext, IAlcanceDatosService alcanceDatos)
    : IRequestHandler<ObtenerCentrosParaSelectorQuery, IReadOnlyList<CentroSelectorDto>>
{
    public async Task<IReadOnlyList<CentroSelectorDto>> Handle(
        ObtenerCentrosParaSelectorQuery request, CancellationToken cancellationToken)
    {
        // Centro.ClienteId repunta contra Empresas desde F3b: "Cliente" es una
        // Empresa contraparte (Empresa.CrearComoCliente).
        var consulta = from centro in centrosContext.Centros
                       join cliente in empresasContext.Empresas on centro.ClienteId equals cliente.Id
                       join empresa in empresasContext.Empresas on centro.EmpresaId equals empresa.Id
                       select new { centro, cliente, empresa };

        var centroIdsVisibles = await alcanceDatos.ObtenerCentroIdsVisiblesAsync(cancellationToken);
        if (centroIdsVisibles is not null)
            consulta = consulta.Where(x => centroIdsVisibles.Contains(x.centro.Id));

        if (request.ClienteId is not null)
            consulta = consulta.Where(x => x.centro.ClienteId == request.ClienteId);

        if (request.EmpresaId is not null)
            consulta = consulta.Where(x => x.centro.EmpresaId == request.EmpresaId);

        return await consulta
            .OrderBy(x => x.cliente.RazonSocial).ThenBy(x => x.centro.Nombre)
            .Select(x => new CentroSelectorDto(x.centro.Id, x.centro.Nombre, x.cliente.RazonSocial, x.empresa.RazonSocial, x.cliente.Id))
            .ToListAsync(cancellationToken);
    }
}
