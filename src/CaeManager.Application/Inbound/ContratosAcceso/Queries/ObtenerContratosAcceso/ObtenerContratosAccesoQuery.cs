using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratosAcceso;

/// <param name="CentroId">Solo los contratos de este Centro de trabajo.</param>
/// <param name="EmpresaContratistaId">Solo los contratos en los que esta Empresa contratista tiene una participación activa
/// (IN-44): una retirada o anulada ya no cuenta, aunque siga siendo la del contrato en la columna de compatibilidad.</param>
/// <param name="SoloVigentesEn">Solo los vigentes ese día, con el criterio de <see cref="ContratoAcceso.EstaVigenteEn"/>.</param>
[AreaDelEncargo("ContratosAcceso")]
public record ObtenerContratosAccesoQuery(Guid? CentroId = null, Guid? EmpresaContratistaId = null, DateOnly? SoloVigentesEn = null)
    : IRequest<IReadOnlyList<ContratoAccesoDto>>;

/// <summary>
/// Listado acotado por el mismo alcance que <c>ObtenerContratoAccesoPorIdQuery</c>: los Clientes empresariales visibles
/// del actor (sin restricción para acceso total). Ordenado por inicio, el más reciente primero.
/// </summary>
public class ObtenerContratosAccesoQueryHandler(
    IContratosAccesoQueryContext contratosContext, IAlcanceDatosService alcanceDatos, IPoliticaNotaInterna politicaNotaInterna, IAutorizacionInbound autorizacionInbound)
    : IRequestHandler<ObtenerContratosAccesoQuery, IReadOnlyList<ContratoAccesoDto>>
{
    public async Task<IReadOnlyList<ContratoAccesoDto>> Handle(ObtenerContratosAccesoQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.LeerInbound, cancellationToken))
            return [];

        var consulta = contratosContext.ContratosAcceso;

        var clienteIdsVisibles = await alcanceDatos.ObtenerClienteIdsVisiblesAsync(cancellationToken);
        if (clienteIdsVisibles is not null)
            consulta = consulta.Where(c => clienteIdsVisibles.Contains(c.ClienteEmpresarialId));

        if (request.CentroId is { } centroId)
            consulta = consulta.Where(c => c.CentroId == centroId);
        if (request.EmpresaContratistaId is { } empresaContratistaId)
            consulta = consulta.Where(c => c.Participaciones.Any(
                p => p.EmpresaContratistaId == empresaContratistaId && p.Estado == EstadoParticipacionContrato.Activa));
        if (request.SoloVigentesEn is { } fecha)
            consulta = consulta.Where(ContratoAcceso.EstaVigenteEn(fecha));

        // ContratoAccesoDto.Desde necesita las participaciones cargadas; la navegación no tiene AutoInclude.
        var contratos = await consulta
            .Include(c => c.Participaciones)
            .AsSplitQuery()
            .OrderByDescending(c => c.FechaInicio).ThenBy(c => c.Id)
            .ToListAsync(cancellationToken);

        var conNotaInterna = await politicaNotaInterna.PuedeLeerAsync(cancellationToken);
        var hoy = DiaDeNegocio.Hoy();

        return contratos
            .Select(c => ContratoAccesoDto.Desde(c, hoy, conNotaInterna))
            .ToList();
    }
}
