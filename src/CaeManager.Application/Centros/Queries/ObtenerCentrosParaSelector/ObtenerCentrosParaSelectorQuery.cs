using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Centros;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Centros.Queries.ObtenerCentrosParaSelector;

/// <param name="ConContratistaPrincipal">
/// Informa <see cref="CentroSelectorDto.ContratistaPrincipalId"/>. Lo pide quien ofrece los Centros de un Cliente
/// empresarial; el resto de selectores no paga esa lectura.
/// </param>
[AreaDelEncargo("Centros")]
public record ObtenerCentrosParaSelectorQuery(Guid? ClienteId = null, Guid? EmpresaId = null, bool ConContratistaPrincipal = false)
    : IRequest<IReadOnlyList<CentroSelectorDto>>;

/// <param name="ClienteId">
/// El Cliente empresarial del Centro. Opcional en el constructor para no obligar a los
/// llamadores que solo pintan nombres; la Query lo informa siempre.
/// </param>
/// <param name="EmpresaId">La Empresa que entra en el Centro. Opcional por el mismo motivo; la Query la informa siempre.</param>
/// <param name="ContratistaPrincipalId">
/// La contratista principal por la que la Empresa entra subcontratada; <c>null</c> si no la hay, si no se pidió o si quien
/// mira no la ve (misma regla que <see cref="PapelDeEntradaEnCentro"/>).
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

        var centros = await consulta
            .OrderBy(x => x.cliente.RazonSocial).ThenBy(x => x.centro.Nombre)
            .Select(x => new CentroSelectorDto(x.centro.Id, x.centro.Nombre, x.cliente.RazonSocial, x.empresa.RazonSocial, x.cliente.Id, x.empresa.Id, null))
            .ToListAsync(cancellationToken);

        return request.ConContratistaPrincipal
            ? await InformarContratistaPrincipalAsync(centros, consulta.Select(x => x.centro), cancellationToken)
            : centros;
    }

    private async Task<IReadOnlyList<CentroSelectorDto>> InformarContratistaPrincipalAsync(
        IReadOnlyList<CentroSelectorDto> centros, IQueryable<Centro> consulta, CancellationToken cancellationToken)
    {
        if (!await alcanceDatos.OperaDesdeElLadoDeGestionAsync(cancellationToken))
            return centros;

        var contratistas = (await consulta
                .ConSuContratistaPrincipal(empresasContext.RelacionesEmpresariales)
                .ToListAsync(cancellationToken))
            .ToDictionary(c => c.CentroId, c => c.ContratistaPrincipalId);

        var visibles = new HashSet<Guid>();
        foreach (var contratistaId in contratistas.Values.Distinct())
        {
            if (await alcanceDatos.ClienteVisibleAsync(contratistaId, cancellationToken))
                visibles.Add(contratistaId);
        }

        return centros
            .Select(c => contratistas.TryGetValue(c.Id, out var contratistaId) && visibles.Contains(contratistaId)
                ? c with { ContratistaPrincipalId = contratistaId }
                : c)
            .ToList();
    }
}
