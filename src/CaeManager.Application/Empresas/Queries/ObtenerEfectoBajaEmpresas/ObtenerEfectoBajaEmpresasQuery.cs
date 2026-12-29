using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Encargo;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Empresas.Queries.ObtenerEfectoBajaEmpresas;

/// <summary>
/// Lo que se ve afectado al dar de baja esas Empresas, para enseñarlo antes de confirmar: los contratos de acceso en los que
/// participan y los Centros en los que figuran como Empresa contratista. La baja de la Empresa contratista corta de inmediato
/// el acceso que depende de su participación. Si solo afecta por ser la Empresa empleadora, el acceso puede durar hasta el fin del día.
/// </summary>
[AreaDelEncargo("Empresas")]
public record ObtenerEfectoBajaEmpresasQuery(IReadOnlyCollection<Guid> EmpresaIds) : IRequest<EfectoBajaEmpresasDto>;

/// <param name="ContratosDeAcceso">Los que la persona puede ver en Inbound.</param>
/// <param name="Centros">Los que la persona ve, por nombre, y que no están ya en <paramref name="ContratosDeAcceso"/>.</param>
/// <param name="HayMasContratos">Hay otros contratos de acceso afectados que la persona no ve.</param>
/// <param name="HayMasCentros">Hay otros Centros afectados que la persona no ve.</param>
public sealed record EfectoBajaEmpresasDto(
    IReadOnlyList<ContratoAfectadoDto> ContratosDeAcceso, IReadOnlyList<string> Centros, bool HayMasContratos, bool HayMasCentros);

/// <param name="SoloComoSubcontratada">La Empresa está en el contrato a través de otra, que es la que lleva la gente.</param>
public sealed record ContratoAfectadoDto(string Centro, string? Nombre, DateOnly FechaInicio, bool SoloComoSubcontratada = false);

public class ObtenerEfectoBajaEmpresasQueryHandler(
    IContratosDeAccesoDeEmpresa contratosDeAcceso, ICentrosQueryContext centrosContext, IAlcanceDatosService alcanceDatos)
    : IRequestHandler<ObtenerEfectoBajaEmpresasQuery, EfectoBajaEmpresasDto>
{
    public async Task<EfectoBajaEmpresasDto> Handle(ObtenerEfectoBajaEmpresasQuery request, CancellationToken cancellationToken)
    {
        // Una Empresa fuera de la cartera no se puede dar de baja: ni se cuenta, para no decir nada de ella.
        var empresas = new List<Guid>();
        foreach (var id in request.EmpresaIds.Distinct())
        {
            if (await alcanceDatos.EmpresaEnAlgunAlcanceDeCarteraAsync(id, cancellationToken))
                empresas.Add(id);
        }

        if (empresas.Count == 0)
            return new([], [], false, false);

        var contratos = await contratosDeAcceso.ListarSinTerminarAsync(empresas, cancellationToken);
        var centros = await centrosContext.Centros
            .Where(c => empresas.Contains(c.EmpresaId))
            .OrderBy(c => c.Nombre).ThenBy(c => c.Id)
            .Select(c => new { c.Id, c.Nombre })
            .ToListAsync(cancellationToken);

        var visibles = await alcanceDatos.ObtenerCentroIdsVisiblesAsync(cancellationToken);
        bool SeVe(Guid centroId) => visibles is null || visibles.Contains(centroId);

        var conContrato = contratos.Visibles.Select(c => c.CentroId).ToHashSet();
        return new(
            contratos.Visibles.Select(c => new ContratoAfectadoDto(c.Centro, c.Nombre, c.FechaInicio, c.SoloComoSubcontratada)).ToList(),
            centros.Where(c => SeVe(c.Id) && !conContrato.Contains(c.Id)).Select(c => c.Nombre).ToList(),
            contratos.HayOcultos, centros.Any(c => !SeVe(c.Id)));
    }
}
